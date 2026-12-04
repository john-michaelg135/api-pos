using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Applications.Probe;

/// <summary>One turn of a Copilot conversation: "user" or "assistant".</summary>
public sealed record ProbeChatTurn(string Role, string Text);

/// <summary>A read-only look-up the model may call. Parameters is a JSON Schema object.</summary>
public sealed record ProbeChatTool(string Name, string Description, object Parameters);

public sealed record ProbeToolCall(string Id, string Name, string Arguments);

public sealed class ProbeChatRequest
{
    public required string System { get; init; }
    public required IReadOnlyList<ProbeChatTurn> Turns { get; init; }
    public IReadOnlyList<ProbeChatTool> Tools { get; init; } = [];
    /// <summary>Runs a look-up and returns its JSON. Never throws for bad input: it returns an error object instead.</summary>
    public Func<ProbeToolCall, CancellationToken, Task<string>>? RunTool { get; init; }
    /// <summary>Runs before each provider is tried, so look-ups made by a failed provider aren't kept.</summary>
    public Action? BeforeAttempt { get; init; }
}

/// <summary>
/// An answer that has started: its first text, and the rest as it arrives. The rest throws if the provider fails
/// partway; the caller then shows that the answer was cut off.
/// </summary>
public sealed class ProbeChatAnswer
{
    public required string Model { get; init; }
    public required string First { get; init; }
    public required IAsyncEnumerable<string> Rest { get; init; }
}

/// <summary>Copilot's model: streams one answer, using look-ups first if it needs them.</summary>
public interface IProbeChatModel
{
    /// <summary>True when at least one provider has a key and a model.</summary>
    bool Configured { get; }

    /// <summary>Null when no provider produced any text.</summary>
    Task<ProbeChatAnswer?> StartAsync(ProbeChatRequest request, CancellationToken ct = default);
}

/// <summary>
/// Groq first, then Gemini, both through their OpenAI-compatible chat endpoints with streaming and tool calls, as
/// CREOMS's advisor does (lib/ai/advisor.ts): a provider that fails before its first text falls through to the next,
/// temperature 0.2, 900 answer tokens (plus room for a thinking model's thinking), at most 5 rounds of look-ups,
/// 45 seconds, no retries. An answer that hits the output limit ends as cut off, never as if it were complete.
/// Never logs prompts, answers or provider error bodies.
/// </summary>
public sealed class ProbeChatModelClient : IProbeChatModel
{
    public const int MaxSteps = 5;
    public const int MaxOutputTokens = 900;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    public const string GroqUrl = "https://api.groq.com/openai/v1/chat/completions";
    public const string GeminiUrl = "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions";

    private sealed record Provider(string Name, string Url, string Key, string Model);

    private readonly IHttpClientFactory _http;
    private readonly ProbeOptions _options;
    private readonly ILogger<ProbeChatModelClient> _logger;

    public ProbeChatModelClient(IHttpClientFactory http, ProbeOptions options, ILogger<ProbeChatModelClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    private IEnumerable<Provider> Providers()
    {
        if (_options.GroqApiKey is { } groqKey && _options.GroqModel is { } groqModel) yield return new("Groq", GroqUrl, groqKey, groqModel);
        if (_options.GeminiApiKey is { } geminiKey && _options.GeminiModel is { } geminiModel) yield return new("Gemini", GeminiUrl, geminiKey, geminiModel);
    }

    public bool Configured => Providers().Any();

    public async Task<ProbeChatAnswer?> StartAsync(ProbeChatRequest request, CancellationToken ct = default)
    {
        foreach (var provider in Providers())
        {
            request.BeforeAttempt?.Invoke();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            try
            {
                var answer = await TryAsync(provider, request, cts);
                if (answer is not null) return answer; // cts now belongs to the answer's stream
                cts.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cts.Dispose();
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status)
            {
                cts.Dispose();
                // The status and what it usually means; never the provider's body, which can echo the prompt.
                _logger.LogWarning("Copilot could not get an answer from {Provider}: HTTP {Status} ({Hint}).",
                    provider.Name, (int)status, ProbeModelClient.Hint((int)status, provider.Name));
            }
            catch (Exception ex)
            {
                cts.Dispose();
                _logger.LogWarning("Copilot could not get an answer from {Provider} ({ExceptionType}).", provider.Name, ex.GetType().Name);
            }
        }
        return null;
    }

    private async Task<ProbeChatAnswer?> TryAsync(Provider provider, ProbeChatRequest request, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var messages = new List<object> { new { role = "system", content = request.System } };
        messages.AddRange(request.Turns.Select(t => (object)new { role = t.Role, content = t.Text }));

        for (var step = 0; step < MaxSteps; step++)
        {
            // The last round offers no look-ups, so the model has to answer.
            var offerTools = request.Tools.Count > 0 && request.RunTool is not null && step < MaxSteps - 1;
            var response = await SendAsync(provider, messages, offerTools ? request.Tools : [], token);
            var reader = new SseReader(await response.Content.ReadAsStreamAsync(token));
            var calls = new SortedDictionary<int, (string Id, string Name, System.Text.StringBuilder Args)>();
            var keep = false;
            try
            {
                while (await reader.NextAsync(token) is { } chunk)
                {
                    if (chunk.Text is { Length: > 0 } text)
                    {
                        keep = true;
                        return new ProbeChatAnswer { Model = provider.Model, First = text, Rest = RestAsync(reader, response, cts) };
                    }
                    foreach (var call in chunk.Calls)
                    {
                        if (!calls.TryGetValue(call.Index, out var acc)) calls[call.Index] = acc = (call.Id ?? "", call.Name ?? "", new());
                        if (!string.IsNullOrEmpty(call.Id) && acc.Id.Length == 0) acc.Id = call.Id;
                        if (!string.IsNullOrEmpty(call.Name) && acc.Name.Length == 0) acc.Name = call.Name;
                        acc.Args.Append(call.Arguments);
                        calls[call.Index] = acc;
                    }
                }
            }
            finally
            {
                if (!keep)
                {
                    reader.Dispose();
                    response.Dispose();
                }
            }

            if (calls.Count == 0 || request.RunTool is null) return null; // ended with neither text nor a look-up

            var made = calls.Select(kv => new ProbeToolCall(kv.Value.Id.Length > 0 ? kv.Value.Id : $"call_{step}_{kv.Key}", kv.Value.Name, kv.Value.Args.ToString())).ToList();
            messages.Add(new
            {
                role = "assistant",
                content = (string?)null,
                tool_calls = made.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.Arguments } }).ToList(),
            });
            foreach (var call in made)
                messages.Add(new { role = "tool", tool_call_id = call.Id, content = await request.RunTool(call, token) });
        }
        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(Provider provider, List<object> messages, IReadOnlyList<ProbeChatTool> tools, CancellationToken token)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = provider.Model,
            ["messages"] = messages,
            ["temperature"] = 0.2,
            ["max_tokens"] = ProbeModelClient.OutputLimit(MaxOutputTokens),
            ["stream"] = true,
        };
        if (provider.Name == "Groq" && ProbeModelClient.ThinksOnGroq(provider.Model)) body["reasoning_effort"] = "low";
        if (tools.Count > 0)
            body["tools"] = tools.Select(t => new { type = "function", function = new { name = t.Name, description = t.Description, parameters = t.Parameters } }).ToList();

        var request = new HttpRequestMessage(HttpMethod.Post, provider.Url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.Key);
        var client = _http.CreateClient(ProbeModelClient.HttpClientName);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"status {status}", null, (System.Net.HttpStatusCode)status);
        }
        return response;
    }

    private static async IAsyncEnumerable<string> RestAsync(SseReader reader, HttpResponseMessage response, CancellationTokenSource cts)
    {
        try
        {
            while (await reader.NextAsync(cts.Token) is { } chunk)
            {
                if (chunk.Text is { Length: > 0 } text) yield return text;
                // Out of room: the caller shows the answer as cut off rather than as finished.
                if (chunk.Finish == "length") throw new InvalidOperationException("answer hit the output limit");
            }
        }
        finally
        {
            reader.Dispose();
            response.Dispose();
            cts.Dispose();
        }
    }

    public sealed record CallDelta(int Index, string? Id, string? Name, string Arguments);
    public sealed record Chunk(string? Text, IReadOnlyList<CallDelta> Calls, string? Finish = null);

    /// <summary>Reads an OpenAI-style server-sent event stream: "data: {json}" lines, ending at "data: [DONE]".</summary>
    public sealed class SseReader(Stream stream) : IDisposable
    {
        private readonly StreamReader _reader = new(stream);
        private bool _done;

        public async Task<Chunk?> NextAsync(CancellationToken ct)
        {
            while (!_done)
            {
                var line = await _reader.ReadLineAsync(ct);
                if (line is null)
                {
                    _done = true;
                    return null;
                }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]")
                {
                    _done = true;
                    return null;
                }
                var chunk = Parse(data);
                if (chunk is not null) return chunk;
            }
            return null;
        }

        /// <summary>One event's text and look-up pieces. An error event throws, so the caller treats the provider as failed.</summary>
        public static Chunk? Parse(string data)
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _)) throw new InvalidOperationException("provider error event");
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return null;
            var choice = choices[0];
            var finish = choice.TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                return finish is null ? null : new Chunk(null, [], finish);
            var text = delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var calls = new List<CallDelta>();
            if (delta.TryGetProperty("tool_calls", out var tc) && tc.ValueKind == JsonValueKind.Array)
            {
                var position = 0;
                foreach (var call in tc.EnumerateArray())
                {
                    var index = call.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) ? n : position;
                    position++;
                    var id = call.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                    string? name = null;
                    var args = string.Empty;
                    if (call.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                    {
                        name = fn.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
                        if (fn.TryGetProperty("arguments", out var a))
                            args = a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : a.GetRawText();
                    }
                    calls.Add(new CallDelta(index, id, name, args));
                }
            }
            return new Chunk(text, calls, finish);
        }

        public void Dispose() => _reader.Dispose();
    }
}
