using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Herrick.AI;

/// <summary>One configured connection: a provider's CLI or API, or a model server on this machine.</summary>
/// <param name="Provider">The provider's name in the settings, such as "claude" or "ollama".</param>
/// <param name="Mode">"cli" for a CLI signed in to your plan, "browser" for ChatGPT in Edge, "api" for a cloud API, or "local" for a model server on this machine.</param>
/// <param name="Model">The model it asks for.</param>
/// <param name="Effort">The reasoning level it asks for, or null for the provider's default.</param>
/// <param name="AllowPayAsYouGo">True when it may spend money: an API, or a plan's paid overage once the plan runs out.</param>
/// <param name="CliPath">The CLI to run, when it isn't the usual one on the PATH. It may hold ${NAME}.</param>
/// <param name="Endpoint">The API's or the model server's URL, when it isn't the usual one. It may hold ${NAME}.</param>
/// <param name="Price">The model's price, for the costs the provider doesn't report.</param>
/// <param name="MonthlyBudget">The most it may spend in a budget month, in US dollars.</param>
/// <param name="ReservePercent">How much of each plan window is kept for you: the CLI stops when only this much is left.</param>
/// <param name="BudgetResetsOn">
/// The day of the month its budget month starts, from 1 to 31: at local midnight, or on the last day of a shorter month.
/// </param>
public sealed record Route(string Provider, string Mode, string Model, string? Effort = null,
    bool AllowPayAsYouGo = false, string? CliPath = null, string? Endpoint = null, Price? Price = null,
    decimal? MonthlyBudget = null, int ReservePercent = 0, int BudgetResetsOn = 1)
{
    /// <summary>
    /// The provider and mode, such as "claude-cli", and for a CLI with a <see cref="Home"/>, that folder's name, as in
    /// "claude-cli-work". A number tells apart those that would share a name, as in "claude-api-2" for a second key.
    /// Just the provider for a local model, such as "ollama".
    /// </summary>
    public string Id { get => field ?? (Mode == "local" ? Provider : $"{Provider}-{Mode}"); init; }

    /// <summary>
    /// The folder a CLI keeps its sign-in in, for another plan than the usual one, or null for the usual one. For
    /// ChatGPT in Edge, the extension's folder, which holds the secret they pair with. It may hold ${NAME}.
    /// </summary>
    public string? Home { get; init; }

    /// <summary>True for an API, where any prompt may be charged. A plan is pay-as-you-go only on paid overage.</summary>
    public bool PayAsYouGo => Mode == "api";

    /// <summary>
    /// When the budget month under way began: local midnight on <see cref="BudgetResetsOn"/>. A monthly budget counts
    /// what was spent since then.
    /// </summary>
    /// <param name="clock">The clock to read, when it isn't the system's.</param>
    public DateTimeOffset BudgetMonthStart(TimeProvider? clock = null) => BudgetMonth(clock ?? TimeProvider.System).Start;

    // The budget month under way, from local midnight on its day to the same time on next month's.
    internal (DateTimeOffset Start, DateTimeOffset End) BudgetMonth(TimeProvider clock)
    {
        var zone = clock.LocalTimeZone;
        var now = clock.GetLocalNow().DateTime;
        var start = ResetIn(now);
        if (start > now) start = ResetIn(now.AddMonths(-1));
        var end = ResetIn(start.AddMonths(1));
        return (new(start, zone.GetUtcOffset(start)), new(end, zone.GetUtcOffset(end)));
    }

    // A month too short for the day starts its budget month on its last day.
    DateTime ResetIn(DateTime month) =>
        new(month.Year, month.Month, Math.Clamp(BudgetResetsOn, 1, DateTime.DaysInMonth(month.Year, month.Month)));

    /// <summary>The API key, or the ${NAME} that holds it. Never shown or logged.</summary>
    internal string? Key { get; init; }

    /// <summary>Claude's API only: the workspace a key that isn't scoped to one uses. It may hold ${NAME}.</summary>
    internal string? Workspace { get; init; }

    /// <summary>ChatGPT in Edge only: true to start a new chat for each prompt, instead of continuing the last one.</summary>
    internal bool NewChat { get; init; }

    /// <summary>
    /// OpenAI's, Claude's and Gemini's APIs only: true to send each prompt to the API's batch service, which costs half
    /// as much and can take hours.
    /// </summary>
    internal bool Batch { get; init; }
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
/// <param name="Name">The same for every provider: a plan's window by its length, such as "5-hour", "7-day" or
/// "1-month", followed by the models it's for when it's for only some, as in "7-day opus"; "credits"; or an API's
/// "requests", "tokens", "input tokens" or "output tokens". A plan that doesn't say how long its window is, like
/// Grok's, is "plan".</param>
/// <param name="Remaining">How much is left, in <paramref name="Unit"/>.</param>
/// <param name="Unit">What it counts.</param>
/// <param name="ResetsAt">When it starts over, if the provider said.</param>
/// <param name="UsedUsd">What was used of it, paid overage included, when the provider counts it in money.</param>
/// <param name="BudgetUsd">What it allows in all, when the provider counts it in money.</param>
public sealed partial record Limit(string Name, double Remaining, LimitUnit Unit, DateTimeOffset? ResetsAt = null,
    decimal? UsedUsd = null, decimal? BudgetUsd = null)
{
    // Credits pay for overage. Running out of them does not close the plan's own windows.
    internal bool Exhausted => Unit != LimitUnit.Credits && Remaining <= 0;

    // A plan's window by its length, however its provider names it: 5-hour, 7-day, or 90-minute.
    internal static string Window(TimeSpan length) =>
        length.TotalMinutes % 1440 == 0 ? $"{length.TotalDays:0}-day"
        : length.TotalMinutes % 60 == 0 ? $"{length.TotalHours:0}-hour"
        : $"{length.TotalMinutes:0}-minute";

    [GeneratedRegex(@"(\d+(?:\.\d+)?)(ms|d|h|m|s)")]
    private static partial Regex DelayPart();

    // Providers report a reset as a time, or as a delay such as 1m20s or 500ms.
    internal static DateTimeOffset? ParseReset(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
            return time;
        var parts = DelayPart().Matches(value);
        if (parts.Count == 0 || string.Concat(parts.Select(m => m.Value)) != value) return null;
        var seconds = parts.Sum(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) *
            (m.Groups[2].Value switch { "ms" => .001, "s" => 1, "m" => 60, "h" => 3600, _ => 86400 }));
        return seconds < (DateTimeOffset.MaxValue - now).TotalSeconds ? now.AddSeconds(seconds) : null;
    }
}

/// <summary>
/// The free resets saved up on a plan, which its provider gives out now and then. Using one fills the plan's windows up
/// again before their time, and it's yours to use when you choose, in the provider's own app.
/// </summary>
/// <param name="Count">How many are left.</param>
/// <param name="ExpiresAt">When the first of them expires, if the provider said.</param>
public sealed record SavedResets(int Count, DateTimeOffset? ExpiresAt = null);

/// <summary>What a client knows about one connection right now. Reading it never sends a prompt.</summary>
/// <param name="Route">The connection.</param>
/// <param name="Status">"available", or why the connection would be skipped, such as "allowance exhausted".</param>
/// <param name="RetryAt">When a cooldown or an exhausted allowance ends.</param>
/// <param name="Limits">The allowances last reported. Empty when the connection has reported none.</param>
/// <param name="CheckedAt">When those allowances were reported.</param>
/// <param name="SpentThisMonth">
/// What a connection with a monthly budget has spent since its budget month began, when that is tracked.
/// </param>
/// <param name="BudgetResetsAt">When a connection's monthly budget starts over, if it has one.</param>
/// <param name="Resets">The resets saved up on its plan, when the provider reports them. Only Codex does.</param>
public sealed record Availability(Route Route, string Status, DateTimeOffset? RetryAt,
    IReadOnlyList<Limit> Limits, DateTimeOffset? CheckedAt, decimal? SpentThisMonth = null,
    DateTimeOffset? BudgetResetsAt = null, SavedResets? Resets = null)
{
    /// <summary>True when the connection would be tried now.</summary>
    public bool IsAvailable => Status == "available";
}

/// <summary>One step in answering a prompt: a connection that was skipped, failed or answered.</summary>
/// <param name="RequestId">The same for every attempt at one prompt.</param>
/// <param name="Id">The connection, such as "claude-cli".</param>
/// <param name="Status">"ok", or the reason for the skip or failure.</param>
/// <param name="Skipped">True when nothing was sent, as when an allowance is used up.</param>
/// <param name="Provider">The connection's provider, such as "claude".</param>
/// <param name="Mode">"cli", "browser", "api" or "local".</param>
/// <param name="Model">The model that answered, as reported, or else the one asked for.</param>
/// <param name="Effort">The reasoning level asked for.</param>
/// <param name="PayAsYouGo">True when this attempt could be charged: an API, or a plan's paid overage.</param>
/// <param name="ElapsedMilliseconds">How long it took, when something was sent.</param>
/// <param name="RetryAt">When this connection may be tried again, if it must wait.</param>
/// <param name="Usage">Tokens and costs, as reported.</param>
/// <param name="Limits">The connection's allowances as last reported.</param>
/// <param name="JsonRepair">What was fixed to read the answer as JSON, if anything.</param>
public sealed record Attempt(string RequestId, string Id, string Status, bool Skipped = false,
    string? Provider = null, string? Mode = null, string? Model = null, string? Effort = null, bool PayAsYouGo = false,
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
