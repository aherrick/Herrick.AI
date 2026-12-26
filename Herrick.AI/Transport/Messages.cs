namespace Herrick.AI;

// What a provider passes back for one attempt. The prompt it is sent is a public Prompt.

internal sealed record Reply(string Text, string? Model = null, Usage? Usage = null, IReadOnlyList<Limit>? Limits = null);

/// <summary>
/// Allowances read by a free check, whether the account pays for overage once they run out, and the resets saved up on it.
/// </summary>
internal sealed record Quota(IReadOnlyList<Limit> Limits, bool Overage = false, SavedResets? Resets = null);

/// <summary>A connection declined or failed this attempt. The client moves on to the next one.</summary>
/// <param name="reason">The attempt's status.</param>
/// <param name="retryAt">When the connection may be tried again, if it must wait.</param>
/// <param name="limits">Allowances the failure reported.</param>
/// <param name="usage">Tokens spent before it failed.</param>
/// <param name="limited">A usage or rate limit stopped it, so reading the allowance again is worthwhile.</param>
internal sealed class Miss(string reason, DateTimeOffset? retryAt = null, IReadOnlyList<Limit>? limits = null,
    Usage? usage = null, bool limited = false) : Exception(reason)
{
    public DateTimeOffset? RetryAt => retryAt;
    public IReadOnlyList<Limit>? Limits => limits;
    public Usage? Usage => usage;
    public bool Limited => limited;
}
