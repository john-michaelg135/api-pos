using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Applications.Probe;

/// <summary>Probe's settings: the morning-run secret and the model keys. All optional; without keys Probe still runs, unworded.</summary>
public sealed class ProbeOptions
{
    public string? CronSecret { get; init; }
    public string? GroqApiKey { get; init; }
    public string? GroqModel { get; init; }
    public string? GeminiApiKey { get; init; }
    public string? GeminiModel { get; init; }

    /// <summary>
    /// Completed sales a period needs before Probe makes cards (PROBE_MIN_ORDERS, default 30). Lower it only to
    /// demo with little data; below about 30 the comparisons rest on too few sales to trust.
    /// </summary>
    public int MinOrders { get; init; } = ProbeRules.MinOrders;

    public static ProbeOptions From(IConfiguration configuration) => new()
    {
        CronSecret = Blank(configuration["PROBE_CRON_SECRET"]),
        GroqApiKey = Blank(configuration["GROQ_API_KEY"]),
        GroqModel = Blank(configuration["GROQ_MODEL"]),
        GeminiApiKey = Blank(configuration["GEMINI_API_KEY"]) ?? Blank(configuration["GOOGLE_GENERATIVE_AI_API_KEY"]),
        GeminiModel = Blank(configuration["GEMINI_MODEL"]),
        MinOrders = MinOrdersFrom(configuration["PROBE_MIN_ORDERS"]),
    };

    /// <summary>A whole number from 1 to 1000; anything else keeps the default.</summary>
    public static int MinOrdersFrom(string? value) =>
        int.TryParse(value?.Trim(), out var n) && n is >= 1 and <= 1000 ? n : ProbeRules.MinOrders;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record ProbeModelReply(string Model, string Json);

/// <summary>Asks a model for one JSON object. Null when no model is set up or none answered.</summary>
public interface IProbeLanguageModel
{
    Task<ProbeModelReply?> AskAsync(string system, string prompt, int maxOutputTokens, TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>
/// Groq first, then Gemini, one bounded try each at temperature 0, as in CREOMS (lib/ai/structured.ts).
/// Never logs prompts, answers or provider error bodies.
/// </summary>
public sealed class ProbeModelClient : IProbeLanguageModel
{
    public const string HttpClientName = "ProbeModels";

    /// <summary>
    /// Extra output room for models that think before answering (Groq's gpt-oss, Gemini 2.5 and later): their thinking
    /// counts toward the output limit, so without this a long answer stops before its end.
    /// </summary>
    public const int ThinkingAllowance = 1024;

    /// <summary>The output limit to send: the answer's own budget plus room for thinking.</summary>
    public static int OutputLimit(int answerTokens) => answerTokens + ThinkingAllowance;

    /// <summary>Groq's gpt-oss models accept reasoning_effort; "low" keeps their thinking short.</summary>
    public static bool ThinksOnGroq(string model) => model.StartsWith("openai/gpt-oss", StringComparison.OrdinalIgnoreCase);

    private readonly IHttpClientFactory _http;
    private readonly ProbeOptions _options;
    private readonly ILogger<ProbeModelClient> _logger;

    public ProbeModelClient(IHttpClientFactory http, ProbeOptions options, ILogger<ProbeModelClient> logger)
    {
        _http = http;
        _options = options;
        _logger = logger;
    }

    public async Task<ProbeModelReply?> AskAsync(string system, string prompt, int maxOutputTokens, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_options.GroqApiKey is { } groqKey && _options.GroqModel is { } groqModel)
        {
            var text = await TryAsync("Groq", timeout, ct, async (client, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/chat/completions")
                {
                    Content = JsonContent.Create(GroqBody(groqModel, system, prompt, maxOutputTokens)),
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", groqKey);
                using var response = await client.SendAsync(request, token);
                if (!response.IsSuccessStatusCode) return Refused("Groq", response);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            });
            if (text is not null) return new ProbeModelReply(groqModel, text);
        }

        if (_options.GeminiApiKey is { } geminiKey && _options.GeminiModel is { } geminiModel)
        {
            var text = await TryAsync("Gemini", timeout, ct, async (client, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(geminiModel)}:generateContent")
                {
                    Content = JsonContent.Create(new
                    {
                        systemInstruction = new { parts = new[] { new { text = system } } },
                        contents = new[] { new { role = "user", parts = new[] { new { text = prompt } } } },
                        generationConfig = new { temperature = 0, maxOutputTokens = OutputLimit(maxOutputTokens), responseMimeType = "application/json" },
                    }),
                };
                request.Headers.Add("x-goog-api-key", geminiKey);
                using var response = await client.SendAsync(request, token);
                if (!response.IsSuccessStatusCode) return Refused("Gemini", response);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
            });
            if (text is not null) return new ProbeModelReply(geminiModel, text);
        }

        return null;
    }

    private static Dictionary<string, object?> GroqBody(string model, string system, string prompt, int maxOutputTokens)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["max_tokens"] = OutputLimit(maxOutputTokens),
            ["response_format"] = new { type = "json_object" },
            ["messages"] = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = prompt },
            },
        };
        if (ThinksOnGroq(model)) body["reasoning_effort"] = "low";
        return body;
    }

    /// <summary>What a provider's refusal usually means, for the server log. Never includes the response body.</summary>
    public static string Hint(int status, string provider) => status switch
    {
        400 => "the request was refused; check the model supports this call",
        401 or 403 => $"the key was rejected; check {provider.ToUpperInvariant()}_API_KEY",
        404 => $"model not found; check {provider.ToUpperInvariant()}_MODEL is a model this key can use",
        429 => "rate limit or free-tier quota reached; try again later",
        >= 500 => "the provider had an error; try again later",
        _ => "unexpected response",
    };

    private string? Refused(string provider, HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        _logger.LogWarning("Probe could not get an answer from {Provider}: HTTP {Status} ({Hint}).", provider, status, Hint(status, provider));
        return null;
    }

    private async Task<string?> TryAsync(string provider, TimeSpan timeout, CancellationToken ct, Func<HttpClient, CancellationToken, Task<string?>> call)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var text = await call(_http.CreateClient(HttpClientName), cts.Token);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Optional assistance being unavailable: the category only.
            _logger.LogWarning("Probe could not get an answer from {Provider} ({ExceptionType}).", provider, ex.GetType().Name);
            return null;
        }
    }
}

/// <summary>Masking and the number check, ported from CREOMS (features/tickets/ai-text.ts, unusual-activity-explain.ts).</summary>
public static class ProbeText
{
    private static readonly Regex ProductCode = new(@"^[A-Z0-9]+(-[A-Z0-9]+)+$", RegexOptions.Compiled);
    private static readonly Regex Size = new(@"^(\d+(?:\.\d+)?)\s*([A-Za-z]+)$", RegexOptions.Compiled);

    /// <summary>
    /// A product as a person says it: "Ube Halaya Smooth (250g pouch)", never "Ube Halaya Smooth UBH-SM-250|Pouch|250g".
    /// Variation names are stored as "CODE|Packaging|Size"; the product code is dropped, as on the Owner Dashboard.
    /// </summary>
    public static string ProductName(string? product, string? variation)
    {
        var name = (product ?? string.Empty).Trim();
        var parts = (variation ?? string.Empty).Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !ProductCode.IsMatch(p))
            .ToList();
        // "Packaging|Size" reads best as "250g pouch".
        if (parts.Count == 2 && Size.Match(parts[1]) is { Success: true }) parts = [parts[1], parts[0]];
        var detail = string.Join(" ", parts.Select(Plain));
        if (detail.Length == 0 || string.Equals(detail, name, StringComparison.OrdinalIgnoreCase)) return name.Length > 0 ? name : detail;
        return name.Length == 0 ? detail : $"{name} ({detail})";
    }

    // " UHJ-250G-CONTAINER|Container|250 G", as runs stored before names were cleaned up wrote it.
    private static readonly Regex StoredVariation = new(@" [A-Z0-9]+(?:-[A-Z0-9]+)+\|[^|""]+\|\d+(?:\.\d+)? ?[A-Za-z]+\b", RegexOptions.Compiled);

    /// <summary>
    /// Text saved before product names were cleaned up, read the way a person says it:
    /// "120 Mesh Ube Powder UHJ-250G-CONTAINER|Container|250 G" → "120 Mesh Ube Powder (250g container)".
    /// </summary>
    public static string TidyStoredNames(string text) =>
        StoredVariation.Replace(text, m => $" ({ProductName(null, m.Value.Trim())})");

    // Comparisons as runs stored before the wording changed wrote them: "against 30 the 30 days before", "None the week before".
    private static readonly Regex StoredAgainst = new(@"against (\S+) the (30 days|week) before", RegexOptions.Compiled);
    private static readonly Regex StoredLinked = new(@"(\bup from \S+|\bNone|₱[\d,]+) the (30 days|week) before", RegexOptions.Compiled);
    private static readonly Regex StoredBare = new(@"\b(for|vs|with|up) the (30 days|week) before", RegexOptions.Compiled);

    /// <summary>
    /// Text saved before the comparison wording changed, read the new way:
    /// "10 sold in the last 30 days, against 30 the 30 days before" → "10 sold in the last 30 days, down from 30 in the previous 30 days".
    /// A percentage compared this way only ever rose (the discount card), so it reads "up from"; a count or amount only fell.
    /// </summary>
    public static string TidyStoredWording(string text)
    {
        text = StoredAgainst.Replace(text, m => $"{(m.Groups[1].Value.EndsWith('%') ? "up from" : "down from")} {m.Groups[1].Value} in the previous {m.Groups[2].Value}");
        text = StoredLinked.Replace(text, m => $"{m.Groups[1].Value} in the previous {m.Groups[2].Value}");
        return StoredBare.Replace(text, m => $"{m.Groups[1].Value} the previous {m.Groups[2].Value}");
    }

    /// <summary>Everything a stored run needs tidied before it is shown: product names, then comparison wording.</summary>
    public static string TidyStored(string text) => TidyStoredWording(TidyStoredNames(text));

    /// <summary>"250 G" → "250g"; "Pouch" → "pouch"; anything with more capitals (an acronym, a brand) stays as it is.</summary>
    private static string Plain(string part)
    {
        if (Size.Match(part) is { Success: true } size) return size.Groups[1].Value + size.Groups[2].Value.ToLowerInvariant();
        return part.Skip(1).Any(char.IsUpper) ? part : part.ToLowerInvariant();
    }

    private static readonly Regex Email = new(@"[^\s@]+@[^\s@]+\.[^\s@]+", RegexOptions.Compiled);
    private static readonly Regex Phone = new(@"\+?\d[\d\s()./\p{Pd}−​-‍⁠]{7,}\d", RegexOptions.Compiled);
    private static readonly Regex Number = new(@"\d+(?:[.,]\d+)*", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"https?://|www\.|(?:^|\s)/[a-z]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] Words =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen",
        "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty", "thirty", "forty", "fifty", "sixty",
        "seventy", "eighty", "ninety", "hundred",
    ];

    private static readonly Dictionary<string, string> WordValue = Words
        .Select((w, i) => (w, value: i <= 20 ? i : i == 28 ? 100 : (i - 18) * 10))
        .ToDictionary(x => x.w, x => x.value.ToString(), StringComparer.OrdinalIgnoreCase);

    private static readonly Regex Word = new($@"\b({string.Join("|", Words)})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Masks the given private values, emails and phone-like numbers.</summary>
    public static string Mask(string text, IEnumerable<string>? privateValues = null)
    {
        foreach (var value in (privateValues ?? []).Where(v => v.Trim().Length > 1).Distinct().OrderByDescending(v => v.Length))
            text = Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(value.Trim())}(?![\p{{L}}\p{{N}}])", "[private]", RegexOptions.IgnoreCase);
        text = Email.Replace(text, "[email]");
        // An order reference (ORD-20261205-0004) looks like a phone number but is how a person names a flagged order (issue #55).
        // Each is set aside under a digit-free placeholder, so a phone number written next to one is still masked.
        var orders = new List<string>();
        text = OrderReference.Replace(text, m =>
        {
            orders.Add(m.Value.ToUpperInvariant());
            return $"\uE000{new string('a', orders.Count)}\uE001";
        });
        text = Phone.Replace(text, "[number]");
        for (var i = orders.Count; i >= 1; i--) text = text.Replace($"\uE000{new string('a', i)}\uE001", orders[i - 1]);
        return text;
    }

    /// <summary>An order number as POS writes it, ORD-YYYYMMDD-####, in any case.</summary>
    public static readonly Regex OrderReference = new(@"(?<![\p{L}\p{N}-])ORD-\d{8}-\d{4}(?![\p{L}\p{N}])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string Norm(string n) => n.Replace(",", string.Empty);

    /// <summary>True when the text quotes no number (in digits or words) and no link that the facts do not hold.</summary>
    public static bool QuotesOnlyFacts(string text, string facts, IReadOnlyDictionary<string, int> numbers)
    {
        if (Link.IsMatch(text)) return false;
        var held = new HashSet<string>(numbers.Values.Select(v => v.ToString()));
        foreach (Match m in Number.Matches(facts)) held.Add(Norm(m.Value));
        foreach (Match m in Word.Matches(facts)) held.Add(WordValue[m.Value]);
        var quoted = Number.Matches(text).Select(m => Norm(m.Value))
            .Concat(Word.Matches(text).Select(m => WordValue[m.Value]));
        return quoted.All(held.Contains);
    }
}
