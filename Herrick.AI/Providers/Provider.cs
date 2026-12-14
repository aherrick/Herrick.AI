namespace Herrick.AI.Providers;

internal abstract class Provider(Route route)
{
    readonly SemaphoreSlim quotaGate = new(1, 1);
    ProviderQuota? quota;
    public Route Route { get; } = route;
    protected string? Effort => Route.Effort == "default" ? null : Route.Effort;
    public virtual bool UsesHttp => Route.Mode == "api";
    public virtual bool SupportsImages => true;
    public virtual bool SupportsQuotaQuery => false;

    public virtual async Task<ProviderQuota?> CheckQuotaAsync(CliCall cli, CancellationToken ct)
    {
        await quotaGate.WaitAsync(ct);
        try
        {
            if (quota is { } saved && (saved.RetryAt > cli.Now ||
                saved.RetryAt == null && cli.Now - saved.CheckedAt < TimeSpan.FromSeconds(60)))
                return saved;
            if (!SupportsQuotaQuery) return null;
            return quota = await ReadAvailabilityAsync(cli, ct);
        }
        finally { quotaGate.Release(); }
    }

    protected virtual async Task<ProviderQuota> ReadAvailabilityAsync(CliCall cli, CancellationToken ct) =>
        QuotaFrom(await ReadQuotaAsync(cli, ct), cli.Now, cli.Later);

    protected virtual ProviderQuota QuotaFrom(Limit[]? limits, DateTimeOffset now, DateTimeOffset fallback) =>
        ProviderQuota.From(limits, now, fallback);

    public void RememberQuota(Limit[]? limits, DateTimeOffset now, DateTimeOffset fallback)
    {
        if (limits != null) quota = QuotaFrom(limits, now, fallback);
    }

    public static Provider Create(Route route) => route.Provider switch
    {
        "claude" => new ClaudeProvider(route),
        "ollama" => new OllamaProvider(route),
        "foundryLocal" => new FoundryLocalProvider(route),
        "azureFoundry" => new AzureFoundryProvider(route),
        "gemini" => new GeminiProvider(route),
        "grok" => new GrokProvider(route),
        "openai" => new OpenAIProvider(route),
        _ => throw new ArgumentException($"Unknown provider: {route.Provider}")
    };

    internal virtual Task<object> BuildApiBodyAsync(ApiCall api, CancellationToken ct) =>
        throw new NotSupportedException("Batch requests are unsupported.");
    internal virtual Reply ParseApiReply(System.Text.Json.Nodes.JsonNode doc) =>
        throw new NotSupportedException("Batch results are unsupported.");

    public abstract Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct);
    public virtual Task<Reply> QueryLocalAsync(CliCall cli, CancellationToken ct) =>
        throw new NotSupportedException($"{Route.Provider} is API only.");

    public virtual Task<Limit[]?> ReadQuotaAsync(CliCall cli, CancellationToken ct) =>
        Task.FromResult<Limit[]?>(null);
}
