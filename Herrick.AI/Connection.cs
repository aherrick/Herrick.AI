using Herrick.AI.Providers;

namespace Herrick.AI;

/// <summary>
/// One configured route and everything this client has learned about it. This is the only place that state lives.
/// A new allowance reading replaces the last one, so a fresh check can lift exhaustion. A failure adds a cooldown,
/// which only ends with time.
/// </summary>
internal sealed class Connection(Provider provider)
{
    sealed record Reading(IReadOnlyList<Limit> Limits, DateTimeOffset CheckedAt, DateTimeOffset? ExhaustedUntil,
        bool Overage, DateTimeOffset? ReservedUntil, SavedResets? Resets);

    readonly Lock sync = new();
    Reading? reading;
    DateTimeOffset cooldownUntil;
    string cooldownReason = "";

    public Provider Provider { get; } = provider;
    public Route Route => Provider.Route;
    // One free check at a time, so concurrent prompts share a single CLI launch.
    public SemaphoreSlim CheckGate { get; } = new(1, 1);
    public IReadOnlyList<Limit>? Limits => reading?.Limits is { Count: > 0 } limits ? limits : null;
    public DateTimeOffset? CheckedAt => reading?.CheckedAt;
    public SavedResets? Resets => reading?.Resets;

    /// <summary>
    /// Records what the provider reported. Exhausted limits close the connection until the latest of their resets,
    /// or <paramref name="fallback"/> when one has no reset, unless paid <paramref name="overage"/> is allowed. A plan
    /// window down to the route's reserve closes it the same way, overage or not.
    /// </summary>
    public void Remember(IReadOnlyList<Limit> limits, bool overage, DateTimeOffset now, DateTimeOffset fallback,
        SavedResets? resets = null)
    {
        DateTimeOffset? Until(IEnumerable<Limit> closing) =>
            closing.Select(l => l.ResetsAt > now ? l.ResetsAt.Value : fallback).Cast<DateTimeOffset?>().Max();
        var reserve = Route.ReservePercent;
        reading = new(limits, now, Until(limits.Where(l => l.Exhausted)), overage,
            reserve > 0 ? Until(limits.Where(l => l.Unit == LimitUnit.Percent && l.Remaining <= reserve)) : null, resets);
    }

    /// <summary>The plan is used up, but paid overage keeps it answering, so a prompt sent now is billed.</summary>
    public bool InOverage(DateTimeOffset now) => reading is { Overage: true, ExhaustedUntil: { } until } && until > now;

    public void CoolDown(DateTimeOffset until, string reason)
    {
        lock (sync)
            if (until > cooldownUntil) (cooldownUntil, cooldownReason) = (until, reason);
    }

    /// <summary>Why this connection must wait and until when, or null when it may be tried.</summary>
    public (string Reason, DateTimeOffset Until)? Wait(DateTimeOffset now)
    {
        var last = reading;
        var exhausted = last is { Overage: false } ? last.ExhaustedUntil : null;
        lock (sync)
        {
            // Report whichever ends last. On a tie: the failure that caused the cooldown, then the allowance.
            (string Reason, DateTimeOffset Until)? wait = cooldownUntil > now ? (cooldownReason, cooldownUntil) : null;
            if (exhausted > now && !(wait?.Until >= exhausted)) wait = ("allowance exhausted", exhausted.Value);
            if (last?.ReservedUntil is { } reserved && reserved > now && !(wait?.Until >= reserved))
                wait = ("reserve reached", reserved);
            return wait;
        }
    }

    /// <summary>A free check is due with no reading, once the reading is older than the cache time, or after a reported reset.</summary>
    public bool CheckDue(DateTimeOffset now, TimeSpan cacheTime) =>
        reading is not { } last || now - last.CheckedAt >= cacheTime ||
        last.Limits.Any(l => l.ResetsAt > last.CheckedAt && l.ResetsAt <= now);
}
