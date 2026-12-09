using System.Text;
using System.Text.Json;
using Api.Middlewares;
using Applications.Probe;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Api.Controllers;

public sealed record ProbeAdvisorTurnDto(string? Role, string? Text);
/// <param name="RestockRef">The latest restock list shown in this conversation, from its answer's done event (issue #96).</param>
public sealed record ProbeAdvisorAskDto(List<ProbeAdvisorTurnDto>? Messages, int? LocationId, string? Intent, long? RestockRef = null);

/// <summary>
/// Copilot on the Probe page (issue #46): one question about the branch, answered as an NDJSON stream from the
/// branch snapshot and read-only look-ups. Predictive restocking sends its cards first. Advice only: nothing here
/// changes the shop or sends a stock request. Logged with the person's name; 40 questions a person a day.
/// </summary>
[ApiController]
[Route("api-pos/probe/advisor")]
public class ProbeAdvisorController : ControllerBase
{
    public const string AskHeader = "x-pos-probe-advisor";
    public const int MaxBodyTurns = 60;
    public const int MaxTurnChars = 20_000;
    public const string Unavailable = "Copilot couldn't answer just now. Try again.";
    public const string NotSetUp = "Copilot isn't set up yet.";
    public const string RestockFallback = "Copilot couldn't write advice just now. The list above comes from your sales and stock.";
    /// <summary>When the model's answer came out empty (all of it left out), so cards never stand in for an answer (issue #96).</summary>
    public const string NoText = "Copilot didn't write an answer to that. Try asking again in other words.";
    public const string Busy = "Copilot is busy answering other questions. Try again in a few seconds; this didn't use one of today's questions.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ProbeInsightService _insights;
    private readonly ProbeAdvisorService _advisor;
    private readonly IProbeChatModel _model;
    private readonly ILogger<ProbeAdvisorController> _logger;
    private readonly IProbeGenerationCapacity _capacity;
    private readonly ProbeCapacityOptions _capacityOptions;

    public ProbeAdvisorController(ProbeInsightService insights, ProbeAdvisorService advisor, IProbeChatModel model, ILogger<ProbeAdvisorController> logger,
        IProbeGenerationCapacity capacity, ProbeCapacityOptions capacityOptions)
    {
        _insights = insights;
        _advisor = advisor;
        _model = model;
        _logger = logger;
        _capacity = capacity;
        _capacityOptions = capacityOptions;
    }

    private void NoStore() => Response.Headers.CacheControl = "private, no-store";

    private static ObjectResult Status(int code, string message) => new(new { ok = false, reason = message }) { StatusCode = code };

    private ProbeViewer? Viewer()
    {
        var user = HttpContext.GetCurrentUser();
        if (user is null) return null;
        var id = !string.IsNullOrWhiteSpace(user.PortalUserId) ? user.PortalUserId! : user.Username;
        var name = !string.IsNullOrWhiteSpace(user.DisplayName) ? user.DisplayName! : user.Username;
        return new ProbeViewer(id, name, user.Role ?? string.Empty, user.LocationIds);
    }

    private async Task<(ProbeViewer? Viewer, ProbeScope? Scope, IActionResult? Refused)> ScopeAsync(int? locationId)
    {
        var viewer = Viewer();
        if (viewer is null) return (null, null, Status(StatusCodes.Status401Unauthorized, "A valid POS session is required."));
        if (!ProbeAccess.MayOpen(viewer.Role)) return (viewer, null, Status(StatusCodes.Status403Forbidden, "Your Role cannot open Probe."));
        var result = await _insights.ResolveScopeAsync(viewer, locationId, HttpContext.RequestAborted);
        return result.Outcome switch
        {
            ProbeScopeOutcome.Allowed => (viewer, result.Scope, null),
            ProbeScopeOutcome.Unassigned => (viewer, null, Status(StatusCodes.Status409Conflict, "You aren't assigned to a branch yet.")),
            _ => (viewer, null, Status(StatusCodes.Status403Forbidden, "You do not have access to this branch.")),
        };
    }

    /// <summary>The conversation, or null when the body is not one: 1 to 60 turns, the last a non-blank question.</summary>
    public static List<ProbeChatTurn>? Turns(ProbeAdvisorAskDto? body)
    {
        var messages = body?.Messages;
        if (messages is null || messages.Count == 0 || messages.Count > MaxBodyTurns) return null;
        if (messages.Any(m => m is null || (m.Role != "user" && m.Role != "assistant") || m.Text is null || m.Text.Length > MaxTurnChars)) return null;
        var last = messages[^1];
        if (last.Role != "user" || string.IsNullOrWhiteSpace(last.Text)) return null;
        return messages.Select(m => new ProbeChatTurn(m.Role!, m.Text!)).ToList();
    }

    // GET api-pos/probe/advisor — how many questions this person has left today, for the drawer's counter.
    [HttpGet]
    public async Task<IActionResult> GetLeft()
    {
        NoStore();
        var viewer = Viewer();
        if (viewer is null) return Status(StatusCodes.Status401Unauthorized, "A valid POS session is required.");
        if (!ProbeAccess.MayOpen(viewer.Role)) return Status(StatusCodes.Status403Forbidden, "Your Role cannot open Probe.");
        int left;
        try { left = await _advisor.LeftTodayAsync(viewer.StaffId, DateTime.UtcNow, HttpContext.RequestAborted); }
        catch (Exception) when (!HttpContext.RequestAborted.IsCancellationRequested) { left = ProbeAdvisorService.DailyCap; }
        return Ok(new { left, cap = ProbeAdvisorService.DailyCap, configured = _model.Configured });
    }

    // POST api-pos/probe/advisor — ask Copilot. NDJSON events: restock, text, cutoff, error, done (with restockRef when
    // this answer showed cards, for a follow-up to send back).
    [HttpPost]
    public async Task<IActionResult> Ask([FromBody] ProbeAdvisorAskDto? body)
    {
        NoStore();
        if (!Request.Headers.TryGetValue(AskHeader, out var marked) || marked.ToString() != "1" ||
            Request.Headers["sec-fetch-site"].ToString() == "cross-site")
            return Status(StatusCodes.Status403Forbidden, "Forbidden request.");
        var turns = Turns(body);
        var intent = body?.Intent;
        if (turns is null || (intent is not null && intent != ProbeAdvisorService.RestockIntent))
            return Status(StatusCodes.Status400BadRequest, "Invalid request.");

        var (viewer, scope, refused) = await ScopeAsync(body!.LocationId);
        if (refused is not null) return refused;

        var restockAsked = intent == ProbeAdvisorService.RestockIntent;
        if (!_model.Configured && !restockAsked) return Status(StatusCodes.Status503ServiceUnavailable, NotSetUp);

        // Code and unrelated tasks get the same short redirect every time, without the model or a question from today's cap (issue #55).
        var kind = restockAsked ? ProbeAskKind.Branch : ProbeAdvisorScope.Classify(turns[^1].Text);
        if (kind == ProbeAskKind.OffTopic)
        {
            await RedirectAsync(viewer!, scope!, turns[^1].Text);
            return new EmptyResult();
        }

        // Issue #66: a generation slot first, so a busy answer uses none of today's questions. The slot is
        // given back however the answer ends (done, failed, or stopped by the person).
        await using var slot = await _capacity.TryAcquireAsync(ProbeGenerationPurposes.Advisor, viewer!.StaffId, HttpContext.RequestAborted);
        if (slot is null)
        {
            Response.Headers.RetryAfter = _capacityOptions.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new ObjectResult(new { ok = false, reason = Busy, limit = "busy", retryAfterSeconds = _capacityOptions.RetryAfterSeconds })
            { StatusCode = StatusCodes.Status503ServiceUnavailable };
        }

        var now = DateTime.UtcNow;
        var question = ProbeAdvisorService.MaskedTurnText(turns[^1].Text.Trim());
        ProbeAdvisorReservation? reservation;
        try
        {
            reservation = await _advisor.ReserveAsync(viewer!, scope!, question, intent, now, HttpContext.RequestAborted);
        }
        catch (Exception) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Status(StatusCodes.Status503ServiceUnavailable, Unavailable);
        }
        if (reservation is null)
            return new ObjectResult(new
            {
                ok = false,
                reason = $"You've used today's {ProbeAdvisorService.DailyCap} questions. They reset at midnight.",
                limit = "daily",
            })
            { StatusCode = StatusCodes.Status429TooManyRequests };

        await StreamAsync(viewer!, scope!, turns, restockAsked, kind == ProbeAskKind.Mixed, reservation, now, body.RestockRef);
        return new EmptyResult();
    }

    private void StartStream()
    {
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "application/x-ndjson; charset=utf-8";
        // no-transform keeps proxies (the web-pos rewrite included) from compressing, which would hold the stream back.
        Response.Headers.CacheControl = "private, no-store, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
    }

    /// <summary>The fixed answer to code or an unrelated task, in the same stream shape as an answer.</summary>
    private async Task RedirectAsync(ProbeViewer viewer, ProbeScope scope, string text)
    {
        int left;
        try { left = await _advisor.LeftTodayAsync(viewer.StaffId, DateTime.UtcNow, HttpContext.RequestAborted); }
        catch (Exception) when (!HttpContext.RequestAborted.IsCancellationRequested) { left = ProbeAdvisorService.DailyCap; }
        StartStream();
        await WriteAsync(new { type = "text", delta = ProbeAdvisorScope.Redirect(text, scope.Name) });
        await WriteAsync(new { type = "done", left, model = (string?)null });
    }

    private async Task WriteAsync(object evt)
    {
        var line = JsonSerializer.Serialize(evt, Json) + "\n";
        // The person may have closed the drawer; what was sent still counts as their answer.
        await Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line), CancellationToken.None);
        await Response.Body.FlushAsync(CancellationToken.None);
    }

    private async Task StreamAsync(ProbeViewer viewer, ProbeScope scope, List<ProbeChatTurn> turns, bool restockAsked, bool mixed, ProbeAdvisorReservation reservation, DateTime now,
        long? restockRef)
    {
        var aborted = HttpContext.RequestAborted;
        StartStream();

        var used = new List<object>();
        ProbeRestockList? restock = null;
        // The cards this answer showed, if any: what the row keeps for a follow-up to refer to (issue #96).
        ProbeRestockList? shownList = null;
        var text = new StringBuilder();
        var model = (string?)null;
        var settled = false;

        async Task Release()
        {
            if (settled) return;
            settled = true;
            try { await _advisor.ReleaseAsync(reservation, CancellationToken.None); }
            catch { _logger.LogError("Copilot could not give a question back."); }
        }
        async Task Finish()
        {
            if (settled) return;
            settled = true;
            try { await _advisor.FinishAsync(viewer, scope, reservation, used, shownList ?? _advisor.RestockShown, text.ToString(), model, now, CancellationToken.None, shownList is not null); }
            catch { _logger.LogError("Copilot could not log an answer."); }
        }

        try
        {
            if (restockAsked)
            {
                try
                {
                    restock = await _advisor.RestockAsync(viewer, scope, now, aborted);
                    await WriteAsync(RestockEvent(restock));
                    shownList = restock;
                }
                catch (Exception) when (!aborted.IsCancellationRequested)
                {
                    restock = null;
                }
            }

            ProbeChatAnswer? answer = null;
            if (_model.Configured)
            {
                // An earlier restock pick reads as the question it stands for, and an answer that was only cards as such (issue #96).
                var asked = ProbeAdvisorService.TrimTurns(turns);
                // The list a follow-up asks about, as it was shown; only this person's, for this branch (issue #96).
                var (earlierState, earlier) = restockAsked
                    ? (ProbeEarlierRestockState.None, null)
                    : await _advisor.EarlierRestockAsync(viewer, scope, restockRef, aborted);
                // Orders named in the conversation and the model report are read fresh for this scope (issue #55).
                var snapshot = await _advisor.SnapshotAsync(viewer, scope, restock, now, asked, aborted, earlierState, earlier);
                answer = await _model.StartAsync(new ProbeChatRequest
                {
                    System = $"{ProbeAdvisorService.SystemFor(viewer, scope)}{(mixed ? "\n" + ProbeAdvisorScope.MixedNote : "")}\n\n## Branch snapshot\n{snapshot}",
                    Turns = asked,
                    Tools = ProbeAdvisorService.Tools,
                    BeforeAttempt = () => used.Clear(),
                    RunTool = async (call, ct) =>
                    {
                        used.Add(new { name = call.Name, input = call.Arguments.Length > 500 ? call.Arguments[..500] : call.Arguments });
                        return await _advisor.RunToolAsync(viewer, scope, call, list => { shownList = list; return WriteAsync(RestockEvent(list)); }, now, ct);
                    },
                }, aborted);
            }

            if (answer is null)
            {
                await Release();
                if (restockAsked && restock is not null)
                {
                    await WriteAsync(new { type = "text", delta = RestockFallback });
                    await WriteAsync(new { type = "done", left = reservation.Left + 1, model = (string?)null });
                }
                else
                {
                    await WriteAsync(new { type = "error", reason = _model.Configured ? Unavailable : NotSetUp, retry = true });
                }
                return;
            }

            model = answer.Model;
            // A model that writes code anyway has it left out as the answer streams (issue #55).
            var code = new ProbeCodeFilter();
            async Task Send(string piece)
            {
                if (piece.Length == 0) return;
                text.Append(piece);
                await WriteAsync(new { type = "text", delta = piece });
            }
            await Send(code.Push(answer.First));
            try
            {
                await foreach (var delta in answer.Rest.WithCancellation(aborted))
                    await Send(code.Push(delta));
                await Send(code.End());
                // Cards, or code left out, never stand in for the answer asked for (issue #96).
                if (string.IsNullOrWhiteSpace(text.ToString())) await Send(NoText);
            }
            catch (OperationCanceledException) when (aborted.IsCancellationRequested)
            {
                await Finish(); // stopped by the person: they got that much
                return;
            }
            catch (Exception)
            {
                await Release();
                await WriteAsync(new { type = "cutoff" });
                return;
            }

            await Finish();
            await WriteAsync(new { type = "done", left = reservation.Left, model, restockRef = shownList is null ? (long?)null : reservation.Id });
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            if (text.Length > 0) await Finish();
            else await Release();
        }
        catch (Exception ex)
        {
            _logger.LogError("Copilot failed ({ExceptionType}).", ex.GetType().Name);
            await Release();
            try { await WriteAsync(new { type = "error", reason = Unavailable, retry = true }); }
            catch { /* the person left */ }
        }
    }

    private static object RestockEvent(ProbeRestockList list) => new
    {
        type = "restock",
        items = list.Items,
        more = list.More,
        covered = list.Covered,
        locationId = list.LocationId,
        scopeName = list.ScopeName,
        horizonDays = ProbeRestockForecast.HorizonDays,
    };
}
