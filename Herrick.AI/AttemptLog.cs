using System.Globalization;

namespace Herrick.AI;

public static class AttemptLog
{
    public static string Format(Attempt attempt)
    {
        var status = attempt.Skipped ? "SKIP" : attempt.Status == "ok" ? "OK" : "FAIL";
        var line = $"[{status}] {attempt.Id}";
        if (status == "OK" && attempt.Provider is "foundryLocal" or "ollama") line += $"  {attempt.Model}";
        if (attempt.Status != "ok") line += $"  {attempt.Status}";
        if (attempt.ElapsedMilliseconds is { } ms) line += $"  {ms:N0} ms";
        if (attempt.RetryAt is { } retry) line += $"  retry {LocalTime(retry)}";
        if (attempt.JsonRepair != null) line += $"  JSON {attempt.JsonRepair}";
        if (attempt.Skipped) return line;

        var lines = new List<string> { line };
        var usage = attempt.Usage;
        var tokens = usage?.InputTokens == null && usage?.OutputTokens == null
            ? "Tokens not reported"
            : $"Tokens {Count(usage.InputTokens)} in + {Count(usage.OutputTokens)} out";
        if (usage?.TotalTokens is { } total) tokens += $" = {total:N0} total";
        if (usage?.CachedInputTokens is > 0) tokens += $"  ({usage.CachedInputTokens:N0} cached)";
        if (usage?.ThinkingTokens is > 0) tokens += $"  ({usage.ThinkingTokens:N0} thinking)";

        var cost = usage switch
        {
            { CostUsd: { } usd } => $"Cost {Dollars(usd)}",
            { ApiEquivalentUsd: { } estimate } => $"API equivalent {Dollars(estimate)} (estimate)",
            _ => "Cost not reported"
        };
        lines.Add($"     {tokens}  |  {cost}");
        if (attempt.Limits is not { Length: > 0 }) lines.Add("     Quota not reported");
        foreach (var limit in attempt.Limits ?? [])
        {
            const string suffix = " percent";
            var remaining = limit.Unit.EndsWith(suffix, StringComparison.Ordinal)
                ? $"{limit.Remaining}% {limit.Unit[..^suffix.Length].Replace('_', ' ')}"
                : $"{limit.Remaining} {limit.Unit}";
            var reset = limit.Reset;
            if (DateTimeOffset.TryParseExact(reset, ["O", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                reset = LocalTime(when);
            lines.Add($"     Remaining {remaining}" + (reset == null ? "" : $"  |  resets {reset}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    static string Count(long? value) => value?.ToString("N0") ?? "?";
    static string Dollars(decimal value) => "$" + value.ToString("0.00########", CultureInfo.InvariantCulture);
    static string LocalTime(DateTimeOffset value) => value.ToLocalTime().ToString("MMM d, HH:mm:ss zzz");
}
