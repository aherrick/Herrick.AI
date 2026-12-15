using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Herrick.AI;

/// <summary>One configured connection: a provider reached through its API, or on this machine.</summary>
/// <param name="Provider">The provider's name in the settings, such as "claude" or "openai".</param>
/// <param name="Mode">"api" for a cloud API, or "local" for a CLI or a model server on this machine.</param>
/// <param name="Model">The model it asks for.</param>
/// <param name="Effort">The reasoning level it asks for, or null for the provider's default.</param>
/// <param name="Metered">True when each prompt costs money, so it runs only with allowMetered.</param>
/// <param name="KeyEnv">The environment variable that holds the API key.</param>
/// <param name="EndpointEnv">The environment variable that holds the API endpoint.</param>
/// <param name="CliPath">The CLI to run, when it isn't the usual one on the PATH.</param>
/// <param name="Endpoint">A local model server's URL, when it isn't the usual one.</param>
/// <param name="Price">The model's price, for the costs the provider doesn't report.</param>
/// <param name="MonthlyBudget">The most it may spend in a calendar month, in US dollars.</param>
public sealed record Route(string Provider, string Mode, string Model, string? Effort = null, bool Metered = false,
    string? KeyEnv = null, string? EndpointEnv = null, string? CliPath = null, string? Endpoint = null,
    Price? Price = null, decimal? MonthlyBudget = null)
{
    /// <summary>The provider and mode, such as "openai-local". No two connections share one.</summary>
    public string Id => $"{Provider}-{Mode}";
}

/// <summary>A model's price in US dollars per million tokens, for the costs a provider doesn't report.</summary>
/// <param name="Input">Per million tokens read.</param>
/// <param name="Output">Per million tokens written, thinking included.</param>
/// <param name="CachedInput">Per million tokens read from the provider's cache. The input price when left out.</param>
public sealed record Price(decimal Input, decimal Output, decimal? CachedInput = null)
{
    /// <summary>What the reported tokens cost, or null when none were reported.</summary>
    internal decimal? Of(Usage usage)
    {
        if (usage.InputTokens == null && usage.OutputTokens == null) return null;
        var cached = usage.CachedInputTokens ?? 0;
        // Thinking reported apart from the output is billed as output.
        var output = (usage.OutputTokens ?? 0) + (usage.ThinkingTokens ?? 0);
        return ((usage.InputTokens ?? 0) - cached) * Input / 1_000_000m + cached * (CachedInput ?? Input) / 1_000_000m +
            output * Output / 1_000_000m;
    }
}

/// <summary>
/// Tokens and costs as the provider reported them. Anything not reported stays null, except a cost that a connection's
/// price can work out.
/// </summary>
/// <param name="InputTokens">Tokens read, cached ones included.</param>
/// <param name="OutputTokens">Tokens written, thinking included where the provider counts it that way.</param>
/// <param name="CachedInputTokens">The input tokens read from the provider's cache, which cost less.</param>
/// <param name="ApiEquivalentUsd">What the prompt would cost at API prices, when a plan covered it.</param>
/// <param name="CostUsd">What the prompt was charged, when the connection bills.</param>
/// <param name="ThinkingTokens">Tokens spent thinking, when reported apart from the output.</param>
public sealed record Usage(long? InputTokens = null, long? OutputTokens = null, long? CachedInputTokens = null,
    decimal? ApiEquivalentUsd = null, decimal? CostUsd = null, long? ThinkingTokens = null)
{
    /// <summary>Input and output tokens together, when both were reported.</summary>
    public long? TotalTokens => InputTokens + OutputTokens;
}

/// <summary>What a <see cref="Limit"/> counts.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LimitUnit>))]
public enum LimitUnit
{
    /// <summary>The share of a plan's window that is left, from 0 to 100.</summary>
    Percent,
    /// <summary>Requests left, as in an API rate limit.</summary>
    Requests,
    /// <summary>Tokens left, as in an API rate limit.</summary>
    Tokens,
    /// <summary>Prepaid credits left, which pay for overage once a plan runs out.</summary>
    Credits
}

/// <summary>One allowance as its provider last reported it, such as a plan window or an API rate limit.</summary>
/// <param name="Name">What the provider calls it, such as "5-hour" or "requests".</param>
/// <param name="Remaining">How much is left, in <paramref name="Unit"/>.</param>
/// <param name="Unit">What it counts.</param>
/// <param name="ResetsAt">When it starts over, if the provider said.</param>
public sealed record Limit(string Name, double Remaining, LimitUnit Unit, DateTimeOffset? ResetsAt = null)
{
    // Credits pay for overage. Running out of them does not close the plan's own windows.
    internal bool Exhausted => Unit != LimitUnit.Credits && Remaining <= 0;

    // Providers report a reset as a time, or as a delay such as 1m20s or 500ms.
    internal static DateTimeOffset? ParseReset(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
            return time;
        var parts = Regex.Matches(value, @"(\d+(?:\.\d+)?)(ms|d|h|m|s)");
        if (parts.Count == 0 || string.Concat(parts.Select(m => m.Value)) != value) return null;
        var seconds = parts.Sum(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) *
            (m.Groups[2].Value switch { "ms" => .001, "s" => 1, "m" => 60, "h" => 3600, _ => 86400 }));
        return seconds < (DateTimeOffset.MaxValue - now).TotalSeconds ? now.AddSeconds(seconds) : null;
    }
}

/// <summary>What a client knows about one connection right now. Reading it never sends a prompt.</summary>
/// <param name="Route">The connection.</param>
/// <param name="Status">"available", or why the connection would be skipped, such as "allowance exhausted".</param>
/// <param name="RetryAt">When a cooldown or an exhausted allowance ends.</param>
/// <param name="Limits">The allowances last reported. Empty when the connection has reported none.</param>
/// <param name="CheckedAt">When those allowances were reported.</param>
public sealed record Availability(Route Route, string Status, DateTimeOffset? RetryAt,
    IReadOnlyList<Limit> Limits, DateTimeOffset? CheckedAt)
{
    /// <summary>True when the connection would be tried now.</summary>
    public bool IsAvailable => Status == "available";
}

/// <summary>One step in answering a prompt: a connection that was skipped, failed or answered.</summary>
/// <param name="RequestId">The same for every attempt at one prompt.</param>
/// <param name="Id">The connection, such as "openai-local".</param>
/// <param name="Status">"ok", or the reason for the skip or failure.</param>
/// <param name="Skipped">True when nothing was sent, as when an allowance is used up.</param>
/// <param name="Provider">The connection's provider, such as "openai".</param>
/// <param name="Mode">"api" or "local", or "batch" for batch work.</param>
/// <param name="Model">The model that answered, as reported, or else the one asked for.</param>
/// <param name="Effort">The reasoning level asked for.</param>
/// <param name="Metered">True when this attempt cost money: a metered connection, or a plan's paid overage.</param>
/// <param name="ElapsedMilliseconds">How long it took, when something was sent.</param>
/// <param name="RetryAt">When this connection may be tried again, if it must wait.</param>
/// <param name="Usage">Tokens and costs, as reported.</param>
/// <param name="Limits">The connection's allowances as last reported.</param>
/// <param name="JsonRepair">What was fixed to read the answer as JSON, if anything.</param>
public sealed record Attempt(string RequestId, string Id, string Status, bool Skipped = false,
    string? Provider = null, string? Mode = null, string? Model = null, string? Effort = null, bool Metered = false,
    long? ElapsedMilliseconds = null, DateTimeOffset? RetryAt = null, Usage? Usage = null,
    IReadOnlyList<Limit>? Limits = null, string? JsonRepair = null);

/// <summary>No configured connection answered. <see cref="Attempts"/> says why each one did not.</summary>
public sealed class UnavailableException(IReadOnlyList<Attempt> attempts) : Exception(attempts.Count == 0
    ? "No configured routes." : string.Join(", ", attempts.Select(a => $"{a.Id} ({a.Status})")))
{
    /// <summary>Every connection, in the order tried, and what happened.</summary>
    public IReadOnlyList<Attempt> Attempts { get; } = attempts;
    /// <summary>The earliest time a connection that had to wait may be tried again.</summary>
    public DateTimeOffset? RetryAt => Attempts.Min(a => a.RetryAt);
}
