using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Herrick.AI;

/// <summary>
/// Your connections and limits, usually read from ai.json. Connections run in the order written: providers top to
/// bottom, and "local" and "api" in their order inside each provider. Leave a provider or mode out to never use it.
/// </summary>
public sealed class Settings
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    // Herrick.AI.Desktop keeps its settings here, so an app without its own uses the computer's.
    static readonly string Shared = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Herrick.AI", "ai.json");

    readonly List<(string Name, ProviderSettings Provider)> providers = [];
    readonly HashSet<string> localFirst = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads ai.json from the working directory, or beside the app, or else the one Herrick.AI.Desktop keeps in
    /// Herrick.AI in the local app data folder, which every app on the computer can share.
    /// </summary>
    public static Settings Load(string? path = null)
    {
        path ??= new[] { "ai.json", Path.Combine(AppContext.BaseDirectory, "ai.json"), Shared }.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException(
                $"No ai.json in the working directory, beside the app, or in {Path.GetDirectoryName(Shared)}.", "ai.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var settings = document.RootElement.Deserialize<Settings>(Json) ?? throw new JsonException("Missing settings.");
        // Deserializing loses the order of "local" and "api" inside a provider, so read it from the document.
        foreach (var provider in document.RootElement.EnumerateObject())
            if (provider.Value.ValueKind == JsonValueKind.Object && provider.Value.EnumerateObject()
                .Select(p => p.Name.ToLowerInvariant()).FirstOrDefault(name => name is "local" or "api") == "local")
                settings.localFirst.Add(provider.Name);
        return settings;
    }

    /// <summary>Write a diagnostic log: connections tried, statuses, tokens and allowances, never prompts or answers.</summary>
    public bool LogToFile { get; init; }
    /// <summary>Where the log goes. By default, Herrick.AI\logs in the local app data folder.</summary>
    public string? LogDirectory { get; init; }
    /// <summary>Read allowances that can be checked for free before sending. On by default.</summary>
    public bool FetchQuota { get; init; } = true;
    /// <summary>
    /// Allow spending beyond flat-rate plans: connections that bill per use, and a plan's paid overage once its
    /// allowance runs out. Off by default.
    /// </summary>
    public bool AllowMetered { get; init; }
    /// <summary>How long one connection gets to answer before the next is tried.</summary>
    public int TimeoutSeconds { get; init; } = 300;
    /// <summary>How long a connection waits after a failure that reported no reset time.</summary>
    public int CooldownSeconds { get; init; } = 300;
    /// <summary>The longest answer to ask for, where the connection takes a limit.</summary>
    public int MaxOutputTokens { get; init; } = 32000;

    // Setting a provider records its position, so routes follow the file or object-initializer order.
    /// <summary>Gemini: the Antigravity CLI (agy) signed in with Google, and the Gemini API.</summary>
    public ProviderSettings? Gemini { get; init => field = Add("gemini", value); }
    /// <summary>Grok: the Grok CLI signed in with xAI, and the xAI API.</summary>
    public ProviderSettings? Grok { get; init => field = Add("grok", value); }
    /// <summary>OpenAI: the Codex CLI signed in with ChatGPT, and the OpenAI API.</summary>
    public ProviderSettings? OpenAI { get; init => field = Add("openai", value); }
    /// <summary>Claude: Claude Code signed in to a Claude plan, and the Claude API.</summary>
    public ProviderSettings? Claude { get; init => field = Add("claude", value); }
    /// <summary>Azure AI Foundry: a deployment's OpenAI-compatible API. API only.</summary>
    public ProviderSettings? AzureFoundry { get; init => field = Add("azureFoundry", value); }
    /// <summary>Foundry Local: models served on this machine. Local only.</summary>
    public ProviderSettings? FoundryLocal { get; init => field = Add("foundryLocal", value); }
    /// <summary>Ollama: models served on this machine. Local only.</summary>
    public ProviderSettings? Ollama { get; init => field = Add("ollama", value); }

    ProviderSettings Add(string name, ProviderSettings? provider)
    {
        if (provider?.Api == null && provider?.Local == null)
            throw new ArgumentException($"Configure api or local for {name}.");
        if (providers.Any(p => p.Name == name))
            throw new JsonException($"Duplicate provider '{name}'. Put api and local in one provider object.");
        providers.Add((name, provider));
        return provider;
    }

    internal IEnumerable<string> KeyVariables => providers.Select(p => p.Provider.Api?.KeyEnv).OfType<string>();

    internal IReadOnlyList<Route> Routes()
    {
        if (providers.Count == 0) throw new ArgumentException("Configure at least one provider.");
        if (TimeoutSeconds is < 1 or > 86400 || CooldownSeconds is < 1 or > 31536000 || MaxOutputTokens < 1)
            throw new ArgumentException("Check timeoutSeconds, cooldownSeconds and maxOutputTokens.");
        return providers.SelectMany(p =>
        {
            var routes = p.Provider.Routes(p.Name);
            return localFirst.Contains(p.Name) ? Enumerable.Reverse(routes) : routes;
        }).ToArray();
    }
}

/// <summary>One provider. Configure "local", "api" or both; each may override the shared model, effort and price.</summary>
/// <param name="Model">The model both modes ask for, unless one names its own. "auto" picks a loaded local model.</param>
/// <param name="Effort">A reasoning level such as "low" or "high". Leave it out for the provider's default.</param>
/// <param name="Api">The provider's cloud API.</param>
/// <param name="Local">The provider's CLI, or its model server on this machine.</param>
/// <param name="Price">The model's price, for the costs the provider doesn't report.</param>
public sealed record ProviderSettings(string Model, string? Effort = null, ApiSettings? Api = null,
    LocalSettings? Local = null, Price? Price = null)
{
    internal Route[] Routes(string name)
    {
        var routes = new List<Route>();
        if (Api is { } api)
            routes.Add(new(name, "api", api.Model ?? Model, api.Effort ?? Effort, api.Metered, api.KeyEnv, api.EndpointEnv,
                Price: api.Price ?? Price, MonthlyBudget: api.MonthlyBudget));
        if (Local is { } local)
            routes.Add(new(name, "local", local.Model ?? Model, local.Effort ?? Effort, local.Metered,
                CliPath: local.CliPath, Endpoint: local.Endpoint, Price: local.Price ?? Price,
                MonthlyBudget: local.MonthlyBudget));
        foreach (var route in routes)
        {
            // Effort reaches CLI arguments, so it must be a plain word.
            if (string.IsNullOrWhiteSpace(route.Model) || route.Effort is { } effort && !Regex.IsMatch(effort, "^[a-z0-9_-]+$")
                || route.Mode == "api" && string.IsNullOrWhiteSpace(route.KeyEnv) || route.MonthlyBudget < 0
                || route.Price is { } price && (price.Input < 0 || price.Output < 0 || price.CachedInput < 0))
                throw new ArgumentException($"Invalid configuration for {route.Id}.");
            // Most providers don't say what a prompt cost, so without a price a budget would never fill up.
            if (route.MonthlyBudget != null && route.Price == null)
                throw new ArgumentException($"Give {route.Id} a price, so its monthly budget can count what it spends.");
        }
        return routes.ToArray();
    }
}

/// <summary>A cloud API. Its key is read from the environment variable named by KeyEnv, never from a file.</summary>
/// <param name="KeyEnv">The environment variable that holds the API key.</param>
/// <param name="EndpointEnv">The environment variable that holds the endpoint. Azure AI Foundry needs one.</param>
/// <param name="Metered">True when calls cost money. Metered connections run only with allowMetered or a budget.</param>
/// <param name="Model">This mode's own model.</param>
/// <param name="Effort">This mode's own reasoning level.</param>
/// <param name="Price">This mode's own price.</param>
/// <param name="MonthlyBudget">
/// The most it may spend in a calendar month, in US dollars. A metered connection with a budget runs without
/// allowMetered until the budget is spent. It needs a price, to count what each prompt cost, and the client must be
/// told what was spent: Herrick.AI.Desktop does that.
/// </param>
public sealed record ApiSettings(string KeyEnv, string? EndpointEnv = null, bool Metered = true,
    string? Model = null, string? Effort = null, Price? Price = null, decimal? MonthlyBudget = null);

/// <summary>A CLI signed in to your subscription, or a model server on this machine.</summary>
/// <param name="CliPath">The CLI to run, when it isn't the usual one on the PATH.</param>
/// <param name="Endpoint">A local model server's URL, when it isn't the usual one.</param>
/// <param name="Metered">True when this connection bills per use, such as a CLI without a plan.</param>
/// <param name="Model">This mode's own model.</param>
/// <param name="Effort">This mode's own reasoning level.</param>
/// <param name="Price">This mode's own price.</param>
/// <param name="MonthlyBudget">The most it may spend in a calendar month, in US dollars, with a price, as for an API.</param>
public sealed record LocalSettings(string? CliPath = null, string? Endpoint = null, bool Metered = false,
    string? Model = null, string? Effort = null, Price? Price = null, decimal? MonthlyBudget = null);
