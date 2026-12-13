using System.Text.RegularExpressions;

namespace Herrick.AI;

public enum ResponseFormat { Text, Json }

public sealed record Route(string Provider, string Mode, string Model, string Effort,
    string Funding, int Order, string? KeyEnv = null, string? EndpointEnv = null, string? CliPath = null,
    bool Enabled = true, bool OverageBlocked = false, string? Endpoint = null)
{
    internal string? InstanceId { get; init; }
    public string Id => InstanceId ?? $"{Provider}-{Mode}";

    internal void Validate()
    {
        if (Mode == "api" && string.IsNullOrWhiteSpace(KeyEnv)
            || Funding is not ("free" or "included" or "credits" or "metered")
            || string.IsNullOrWhiteSpace(Model) || string.IsNullOrWhiteSpace(Effort)
            || !Regex.IsMatch(Effort, "^[a-z0-9_-]+$"))
            throw new ArgumentException($"Invalid configuration for {Id}.");
    }
}

public sealed record Part(string? Text = null, string? ImagePath = null);
public sealed record Request(IReadOnlyList<Part> Parts, string Instructions = "", string? Schema = null)
{
    internal bool JsonOnly { get; init; }
    internal int? MaxOutputTokens { get; init; }
}
public sealed record Usage(long? InputTokens = null, long? OutputTokens = null, long? CachedInputTokens = null,
    decimal? ApiEquivalentUsd = null, decimal? CostUsd = null, long? ThinkingTokens = null)
{
    public long? TotalTokens => InputTokens + OutputTokens;
}
public sealed record Limit(string Unit, string Remaining, string? Reset = null);
public sealed record Attempt(string Id, string Status, DateTimeOffset? RetryAt = null, Usage? Usage = null, Limit[]? Limits = null,
    string? Provider = null, string? Mode = null, string? Model = null, string? Effort = null,
    string? Funding = null, bool Skipped = false, long? ElapsedMilliseconds = null, string? JsonRepair = null, string? RequestId = null);
public sealed record Result<T>(T Data, Route Route, string Model, IReadOnlyList<Attempt> Attempts)
{
    public string Text { get; init; } = "";
    public string Provider => Route.Provider;
    public string Effort => Route.Effort;
    public Usage? Usage => Attempts[^1].Usage;
    public Limit[]? Limits => Attempts[^1].Limits;
}
public sealed class UnavailableException(IReadOnlyList<Attempt> attempts)
    : Exception(attempts.Count == 0 ? "No enabled routes." : string.Join(", ", attempts.Select(x => $"{x.Id} ({x.Status})")))
{
    public IReadOnlyList<Attempt> Attempts { get; } = attempts;
    public DateTimeOffset? RetryAt => Attempts.Min(a => a.RetryAt);
}

internal record Reply(string Text, string? Model = null, DateTimeOffset? Reset = null, Usage? Usage = null, Limit[]? Limits = null);
internal class Miss(string reason, DateTimeOffset? until = null, Limit[]? limits = null) : Exception(reason)
{
    public Limit[]? Limits => limits;
    public DateTimeOffset? Until => until;
}
