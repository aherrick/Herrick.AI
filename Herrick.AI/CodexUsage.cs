using System.Globalization;
using System.Text.Json.Nodes;

namespace Herrick.AI;

public sealed record CodexWindow(double UsedPercent, int? WindowDurationMins, DateTimeOffset? ResetsAt)
{
    public double RemainingPercent => Math.Clamp(100 - UsedPercent, 0, 100);
}

public sealed record CodexCredits(bool? HasCredits, bool? Unlimited, string? Balance);

/// <summary>A snapshot of the default Codex allowance, without making an inference request.</summary>
public sealed record CodexUsage(string? PlanType, CodexWindow? Primary, CodexWindow? Secondary,
    CodexCredits? Credits, int? AvailableResetCredits, DateTimeOffset CheckedAt)
{
    internal DateTimeOffset? ExhaustedUntil(DateTimeOffset now) =>
        new[] { Primary, Secondary }.OfType<CodexWindow>()
            .Where(w => w.UsedPercent >= 100 && w.ResetsAt > now).Select(w => w.ResetsAt).Max();

    internal Limit[] Limits()
    {
        var limits = new List<Limit>();
        foreach (var (name, window) in new[] { ("primary", Primary), ("secondary", Secondary) })
            if (window != null)
            {
                var duration = window.WindowDurationMins is { } mins ? $" {mins} min" : "";
                limits.Add(new($"Codex {name}{duration} percent",
                    window.RemainingPercent.ToString("0.##", CultureInfo.InvariantCulture), window.ResetsAt?.ToString("O")));
            }
        if (Credits?.Balance is { } balance) limits.Add(new("Codex credits", balance));
        if (Credits?.Unlimited == true) limits.Add(new("Codex credits", "unlimited"));
        return limits.ToArray();
    }

    internal static CodexUsage Parse(JsonNode result, DateTimeOffset now)
    {
        var bucket = result["rateLimitsByLimitId"]?["codex"] ?? result["rateLimits"];
        if (bucket == null || bucket["limitId"]?.ToString() is { } id && id != "codex")
            throw new Miss("Codex allowance unavailable");
        static CodexWindow? Window(JsonNode? w) => w?["usedPercent"] is { } used
            ? new(used.GetValue<double>(), (int?)w["windowDurationMins"],
                w["resetsAt"] is { } reset ? DateTimeOffset.FromUnixTimeSeconds(reset.GetValue<long>()) : null) : null;
        var credits = bucket["credits"];
        return new((string?)bucket["planType"], Window(bucket["primary"]), Window(bucket["secondary"]),
            credits == null ? null : new((bool?)credits["hasCredits"], (bool?)credits["unlimited"], credits["balance"]?.ToString()),
            (int?)result["rateLimitResetCredits"]?["availableCount"], now);
    }
}
