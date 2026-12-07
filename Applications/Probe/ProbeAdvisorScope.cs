using System.Text;
using System.Text.RegularExpressions;

namespace Applications.Probe;

/// <summary>What the latest message asks for, as far as Copilot's scope goes (issue #55).</summary>
public enum ProbeAskKind
{
    /// <summary>A question about the branch: answered by the model.</summary>
    Branch,
    /// <summary>Only code or an unrelated task: answered with a fixed redirect, never by the model.</summary>
    OffTopic,
    /// <summary>A branch question plus code or an unrelated task: the model answers the branch part and declines the rest.</summary>
    Mixed,
}

/// <summary>
/// Keeps Copilot to the branch's sales, stock, flagged orders and the Probe model report (issue #55). The check runs on
/// the server for every question, follow-ups included, so the boundary doesn't depend on how the model words a reply:
/// a request for code or an unrelated task gets the same short redirect whatever its length, language or framing.
/// </summary>
public static class ProbeAdvisorScope
{
    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // A programming or query language, or code itself, named outright.
    private static readonly Regex Language = new(
        @"(?<![\w])(python|javascript|typescript|java|kotlin|golang|php|perl|c#|c\+\+|csharp|sql|mysql|postgresql|bash|powershell|html|css|jsx|tsx|regexp?|json|yaml|curl|vba|pseudo-?code)(?![\w])",
        Options);

    // Words that are code only when something is asked to be produced ("write a script"), not in "the function of the model".
    private static readonly Regex CodeThing = new(
        @"\b(scripts?|snippets?|programs?|functions?|endpoints?|apis?|macros?|algorithms?|excel formulas?|source)\b",
        Options);

    // "code" on its own is code unless it names a product, item, order, promo or similar ("Which product code is running low?").
    private static readonly Regex Code = new(
        @"(?<!\b(product|item|sku|variation|promo|discount|order|bar|qr|branch|location|reference|ref|voucher|coupon|error|status)\s)\bcodes?\b",
        Options);

    // An ask to produce something: the verb that turns a mention into a request.
    private static readonly Regex Produce = new(
        @"\b(write|give|show|make|generate|create|build|code|program|print|send|provide|draft|compose|need|want|lines? of|sample|example|fix|debug|convert|translate|gawa|gawin|gawan|isulat|sulat|bigyan|bigay|pakita)\b",
        Options);

    // A task that is plainly not about the branch, even without code.
    private static readonly Regex Unrelated = new(
        @"\b(poem|poems|essay|essays|song|lyrics|story|stories|joke|jokes|homework|assignment|thesis|resume|cover letter|tula|kanta|kwento|biro|takdang[- ]aralin)\b",
        Options);

    // What a branch question talks about.
    private static readonly Regex Topic = new(
        @"\b(alerts?|anomal(y|ies)|flagged|flag|ord-\d|orders?|sales?|sold|sell(ing|er|ers)?|stocks?|restock(ing)?|forecast|inventory|products?|items?|refunds?|voids?|discounts?|cashiers?|branch(es)?|store|model|accuracy|precision|recall|f1|report|reviews?|dismiss(ed)?|losses|loss|best ?seller|slow|benta|paninda|tinda|imbentaryo)\b",
        Options);

    // What a clause asks the model to explain or judge (as opposed to the thing the code should do).
    private static readonly Regex Ask = new(
        @"^\s*((please|pls|paki)\s+)?(explain|what|why|which|how|should|is|are|was|were|do|does|did|can|could|tell|summari[sz]e|check|compare|ano|bakit|alin|paano|dapat|ilan|sino|kailan)\b",
        Options);

    private static readonly Regex Clauses = new(@"[.?!;\n]+|,|\b(?:and|then|also|plus|tapos|pati|at saka)\b", Options);

    private static bool AsksForCode(string clause) =>
        Language.IsMatch(clause) && (Produce.IsMatch(clause) || !Topic.IsMatch(clause))
        || (Code.IsMatch(clause) || CodeThing.IsMatch(clause)) && Produce.IsMatch(clause);

    private static bool AsksForUnrelated(string clause) => Unrelated.IsMatch(clause) && Produce.IsMatch(clause);

    /// <summary>Whether the message is a branch question, only code or an unrelated task, or both.</summary>
    public static ProbeAskKind Classify(string text)
    {
        var parts = Clauses.Split(text).Where(p => !string.IsNullOrWhiteSpace(p) && p.Trim().Length > 2).ToList();
        if (parts.Count == 0) return ProbeAskKind.Branch;
        var offTopic = parts.Where(p => AsksForCode(p) || AsksForUnrelated(p)).ToList();
        if (offTopic.Count == 0) return ProbeAskKind.Branch;
        // A separate clause that asks about the branch is answered; the code it asks for in another clause is not.
        var branch = parts.Except(offTopic).Any(p => Topic.IsMatch(p) && Ask.IsMatch(p));
        return branch ? ProbeAskKind.Mixed : ProbeAskKind.OffTopic;
    }

    /// <summary>
    /// The fixed reply to code or an unrelated task: one line on the boundary and one question the person can ask instead,
    /// picked from what they mentioned. Never code, commands or how POS works inside.
    /// </summary>
    public static string Redirect(string text, string branch)
    {
        string offer;
        if (Regex.IsMatch(text, @"\b(restock|forecast|stocks?|inventory|running low|paninda|imbentaryo)\b", Options))
            offer = $"I can help you interpret {branch}'s restock forecast. Which product would you like to check?";
        else if (Regex.IsMatch(text, @"\b(alerts?|anomal(y|ies)|flagged|ord-\d|orders?|dismiss)\b", Options))
            offer = $"I can explain a flagged order at {branch} and what to check before you review it. Which order reference would you like to look at?";
        else if (Regex.IsMatch(text, @"\b(model|accuracy|precision|recall|f1)\b", Options))
            offer = "I can explain the Model Accuracy report on the Probe page. What would you like to know about it?";
        else if (Regex.IsMatch(text, @"\b(sales?|sold|refunds?|best ?seller|benta)\b", Options))
            offer = $"I can walk you through {branch}'s sales and refunds. Which product or period should I look at?";
        else
            offer = $"Try asking: \"Which products at {branch} are running low?\"";
        return $"That's outside what Copilot does: I only help with {branch}'s sales, stock, flagged orders and the Probe model report, and I don't write code. {offer}";
    }

    /// <summary>For a mixed message: tells the model which part to leave out.</summary>
    public const string MixedNote =
        "The latest message also asks for code or a task outside the branch. Answer only the branch question in it, then say in one short sentence that you don't write code or do unrelated tasks. Give no code, pseudocode, commands or API details.";

    private static readonly Regex Fenced = new(@"```[\s\S]*?(```|$)", RegexOptions.Compiled);

    /// <summary>Shown where a fenced block of code was left out of an answer.</summary>
    public const string CodeLeftOut = "_(Code left out: Copilot doesn't write code.)_";

    /// <summary>An earlier answer without its code, so an old reply can't lead the model back into writing more.</summary>
    public static string WithoutCode(string text) => Fenced.Replace(text, CodeLeftOut);
}

/// <summary>
/// Drops fenced code blocks from an answer as it streams, in case a model writes one anyway (issue #55). A fence split
/// across pieces is held back until it can be told apart from text; the rest streams as it comes.
/// </summary>
public sealed class ProbeCodeFilter
{
    private const string Fence = "```";
    private readonly StringBuilder _held = new();
    private bool _inCode;

    /// <summary>The part of <paramref name="delta"/> that may be shown now.</summary>
    public string Push(string delta)
    {
        _held.Append(delta);
        var text = _held.ToString();
        _held.Clear();
        var shown = new StringBuilder();
        var at = 0;
        while (at < text.Length)
        {
            var fence = text.IndexOf(Fence, at, StringComparison.Ordinal);
            if (fence < 0)
            {
                // Hold back trailing backticks: they may be the start of a fence.
                var rest = text[at..];
                var ticks = rest.Length - rest.TrimEnd('`').Length;
                if (!_inCode) shown.Append(rest[..^ticks]);
                _held.Append(rest[^ticks..]);
                break;
            }
            if (!_inCode)
            {
                shown.Append(text, at, fence - at);
                shown.Append(ProbeAdvisorScope.CodeLeftOut);
            }
            _inCode = !_inCode;
            at = fence + Fence.Length;
        }
        return shown.ToString();
    }

    /// <summary>What is left at the end of the answer: held backticks, unless they were inside code.</summary>
    public string End()
    {
        var rest = _inCode ? string.Empty : _held.ToString();
        _held.Clear();
        return rest;
    }
}
