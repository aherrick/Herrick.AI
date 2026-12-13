using System.Globalization;
using System.Text.RegularExpressions;

namespace Herrick.AI;

internal sealed record ProviderQuota(Limit[]? Limits, DateTimeOffset CheckedAt, DateTimeOffset? RetryAt)
{
    public static ProviderQuota From(Limit[]? limits, DateTimeOffset now, DateTimeOffset fallback)
    {
        var exhausted = limits?.Where(l =>
            (l.Unit.EndsWith(" percent", StringComparison.Ordinal) ||
                l.Unit is "requests" or "tokens" or "input-tokens" or "output-tokens") &&
            double.TryParse(l.Remaining, NumberStyles.Float, CultureInfo.InvariantCulture, out var left) && left <= 0)
            .Select(l => Reset(l.Reset, now) is { } reset && reset > now ? reset : fallback).ToArray();
        return new(limits, now, exhausted is { Length: > 0 } ? exhausted.Max() : null);
    }

    public static DateTimeOffset? Reset(string? value, DateTimeOffset now)
    {
        if (value == null) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date))
            return date;
        // API headers can express a reset delay such as 1m20s or 500ms.
        var matches = Regex.Matches(value, @"(\d+(?:\.\d+)?)(ms|d|h|m|s)");
        if (matches.Count == 0 || string.Concat(matches.Select(m => m.Value)) != value) return null;
        var seconds = matches.Sum(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) *
            (m.Groups[2].Value switch { "ms" => .001, "s" => 1, "m" => 60, "h" => 3600, _ => 86400 }));
        return seconds <= TimeSpan.MaxValue.TotalSeconds && seconds < (DateTimeOffset.MaxValue - now).TotalSeconds
            ? now.AddSeconds(seconds) : null;
    }
}
