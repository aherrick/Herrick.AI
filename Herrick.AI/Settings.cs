using System.Text.Json;
using System.Text.Json.Serialization;

namespace Herrick.AI;

public sealed class Settings
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static Settings Load(string? path = null)
    {
        path ??= File.Exists("ai.json") ? "ai.json" : Path.Combine(AppContext.BaseDirectory, "ai.json");
        return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json)
            ?? throw new JsonException("Missing settings.");
    }

    public bool LogToFile { get; init; }
    public string? LogDirectory { get; init; }
    public bool FetchQuota { get; init; } = true;
    public bool AllowMetered { get; init; }
    public int TimeoutSeconds { get; init; } = 300;
    public int CooldownSeconds { get; init; } = 300;
    public int MaxOutputTokens { get; init; } = 32000;

    // Keep declaration order for providers with the same priority.
    readonly Dictionary<string, ProviderSettings> providers = new();

    public ProviderSettings? FoundryLocal { get; init => field = Add("foundryLocal", value); }
    public ProviderSettings? Ollama { get; init => field = Add("ollama", value); }
    public ProviderSettings? Gemini  { get; init => field = Add("gemini", value); }
    public ProviderSettings? AzureFoundry { get; init => field = Add("azureFoundry", value); }
    public ProviderSettings? Claude  { get; init => field = Add("claude", value); }
    public ProviderSettings? OpenAI  { get; init => field = Add("openai", value); }
    public ProviderSettings? Grok    { get; init => field = Add("grok", value); }

    ProviderSettings Add(string name, ProviderSettings? provider)
    {
        if (provider?.Api == null && provider?.Local == null)
            throw new ArgumentException($"Configure api or local for {name}.");
        if (!providers.TryAdd(name, provider))
            throw new JsonException($"Duplicate provider '{name}'. Put api and local in one provider object.");
        return provider;
    }

    readonly List<Route> instances = [];

    internal void AddInstance(string name, ProviderSettings provider, string? id, string? endpoint)
    {
        var route = provider.Expand(name).Single();
        var index = instances.Count(r => r.Provider == name && r.Mode == route.Mode);
        id ??= index == 0 ? route.Id : $"{route.Id}-{index + 1}";
        if (string.IsNullOrWhiteSpace(id) || instances.Any(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Missing or duplicate provider ID.");
        instances.Add(route with { InstanceId = id, Endpoint = endpoint });
    }

    internal IEnumerable<string> KeyVariables => providers.Values.Select(p => p.Api?.KeyEnv)
        .Concat(instances.Select(r => r.KeyEnv)).OfType<string>();

    internal IEnumerable<Route> GetRoutes()
    {
        if (providers.Count == 0 && instances.Count == 0 || TimeoutSeconds is < 1 or > 86400
            || CooldownSeconds is < 1 or > 31536000 || MaxOutputTokens < 1)
            throw new ArgumentException("Check providers, timeout, cooldown and token limit.");

        IEnumerable<Route> routes = instances.Count != 0 ? instances : providers.SelectMany(pair => pair.Value.Expand(pair.Key))
            .OrderBy(r => r.Order);
        foreach (var route in routes)
        {
            route.Validate();
            yield return route;
        }
    }
}

public sealed record ProviderSettings(string Model, string Effort = "default", bool Enabled = true,
    ApiSettings? Api = null, LocalSettings? Local = null)
{
    internal IEnumerable<Route> Expand(string name)
    {
        if (Api is { } api)
            yield return new(name, "api", api.Model ?? Model, api.Effort ?? Effort,
                api.Funding, api.Order, api.KeyEnv, api.EndpointEnv,
                Enabled: Enabled && api.Enabled, OverageBlocked: api.OverageBlocked);

        if (Local is { } local)
            yield return new(name, "local", local.Model ?? Model, local.Effort ?? Effort,
                local.Funding, local.Order, CliPath: local.CliPath, Endpoint: local.Endpoint,
                Enabled: Enabled && local.Enabled, OverageBlocked: local.OverageBlocked);
    }
}

public sealed record ApiSettings(string KeyEnv, string? EndpointEnv = null, string Funding = "metered",
    string? Model = null, string? Effort = null, bool Enabled = true, bool OverageBlocked = false, int Order = 0);

public sealed record LocalSettings(string? CliPath = null, string? Endpoint = null, string Funding = "included",
    string? Model = null, string? Effort = null, bool Enabled = true, bool OverageBlocked = false, int Order = 0);
