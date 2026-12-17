using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Herrick.AI;

/// <summary>
/// Your connections and limits, usually read from ai.json. What you have already paid for goes first, in the order
/// written: providers' clis top to bottom, and local models. APIs come after them, in the same order, and each api in
/// the file may spend. Leave a provider or connection out to never use it. Each entry is named for its provider, such
/// as "claude", or has a name of your own and says which provider it is, as a second account does.
/// </summary>
public sealed class Settings
{
    // ai.json is written by hand, so it may explain itself in comments.
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    static readonly JsonDocumentOptions Document = new()
    {
        CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    // Herrick.AI.Desktop keeps its settings here, so an app without its own uses the computer's.
    static readonly string Shared = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Herrick.AI", "ai.json");

    // Every provider an entry can be. Foundry Local and Ollama serve a model on this machine. The rest have a cli, an
    // api or both.
    static readonly string[] Kinds = ["gemini", "grok", "openai", "claude", "copilot", "azureFoundry", "openaiCompatible",
        "foundryLocal", "ollama"];
    static readonly string[] LocalModels = ["foundryLocal", "ollama"];

    readonly List<(string Name, object Entry, Func<Settings, Route[]> Routes)> entries = [];
    string[]? keyVariables;

    /// <summary>
    /// Reads ai.json from the working directory, or beside the app, or else the one Herrick.AI.Desktop keeps in
    /// Herrick.AI in the local app data folder, which every app on the computer can share.
    /// </summary>
    public static Settings Load(string? path = null)
    {
        path ??= AppFile() ?? (File.Exists(Shared) ? Shared : null) ?? throw new FileNotFoundException(
            $"No ai.json in the working directory, beside the app, or in {Path.GetDirectoryName(Shared)}.", "ai.json");
        return Parse(File.ReadAllText(path));
    }

    /// <summary>Reads settings written as in ai.json, comments and all.</summary>
    public static Settings Parse(string json)
    {
        using var document = JsonDocument.Parse(json, Document);
        var outdated = new List<string>();
        Outdated(document.RootElement, "", outdated);
        if (outdated.Count > 0)
            throw new JsonException("ai.json has settings from Herrick.AI 1. Change them like this:" +
                string.Concat(outdated.Select(change => Environment.NewLine + "- " + change)));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return document.RootElement.Deserialize<Settings>(Json) ?? throw new JsonException("Missing settings.");
        // A setting that no longer does anything is passed over, so a file written for an earlier version still loads.
        var root = JsonObject.Create(document.RootElement)!;
        var retired = root.Select(p => p.Key).Where(name => Retired.Contains(name, StringComparer.OrdinalIgnoreCase));
        foreach (var name in retired.ToArray()) root.Remove(name);
        // Each object is a connection's entry, kept in the order written. The rest are settings for every connection.
        var entries = root.Where(p => p.Value is JsonObject).ToArray();
        foreach (var (name, _) in entries) root.Remove(name);
        var settings = root.Deserialize<Settings>(Json) ?? throw new JsonException("Missing settings.");
        foreach (var (name, entry) in entries) settings.Read(name, (JsonObject)entry!);
        return settings;
    }

    // An entry under a provider's name is that provider. Any other name is your own, such as "claudeWork" for a second
    // Claude account, and its "provider" says which provider it is.
    void Read(string name, JsonObject entry)
    {
        var own = Kind(name);
        var given = entry["provider"];
        entry.Remove("provider");
        string provider;
        if (given == null)
            provider = own ?? throw new JsonException($"{name} isn't a setting or a provider. To give a connection a " +
                "name of your own, say which provider it is, as in \"provider\": \"claude\".");
        else
        {
            provider = (given.GetValueKind() == JsonValueKind.String ? Kind(given.GetValue<string>()) : null) ??
                throw new JsonException($"{name}'s provider must be one of {string.Join(", ", Kinds)}.");
            if (own != null && own != provider)
                throw new JsonException($"{name} is a provider's name, so it can't be {provider}. Give it a name of your own.");
            // Letters and digits only, so its id, such as claudeWork-cli, is no other connection's.
            if (own == null && (name.Length == 0 || !name.All(char.IsAsciiLetterOrDigit)))
                throw new JsonException($"Name {name} with letters and digits only, such as claudeWork.");
        }
        name = own ?? name;
        object value;
        try
        {
            value = LocalModels.Contains(provider)
                ? entry.Deserialize<LocalModelSettings>(Json)! : entry.Deserialize<ProviderSettings>(Json)!;
        }
        catch (JsonException e) { throw new JsonException($"{name}: {e.Message}", e); }
        if (value is LocalModelSettings local) Add(name, provider, local);
        else Add(name, provider, (ProviderSettings)value);
    }

    // A provider's name as Herrick.AI writes it, whatever its case, or null for a name that isn't one.
    static string? Kind(string name) => Kinds.FirstOrDefault(kind => kind.Equals(name, StringComparison.OrdinalIgnoreCase));

    // maxOutputTokens capped every answer. Each AI now answers at its own length.
    static readonly string[] Retired = ["maxOutputTokens"];

    /// <summary>
    /// The app's own ai.json, in the working directory or else beside the app, or null when it has none. The one
    /// Herrick.AI.Desktop keeps doesn't count.
    /// </summary>
    internal static string? AppFile()
    {
        var shared = Path.GetFullPath(Shared);
        return new[] { "ai.json", Path.Combine(AppContext.BaseDirectory, "ai.json") }.Select(Path.GetFullPath)
            .FirstOrDefault(path => File.Exists(path) && !string.Equals(path, shared, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Write a diagnostic log: connections tried, statuses, tokens and allowances, never prompts or answers.</summary>
    public bool LogToFile { get; init; }
    /// <summary>Where the log goes, and it may hold ${NAME}. By default, Herrick.AI\logs in the local app data folder.</summary>
    public string? LogDirectory { get; init; }
    /// <summary>Read allowances that can be checked for free before sending. On by default.</summary>
    public bool FetchQuota { get; init; } = true;
    /// <summary>
    /// Allow a plan's paid overage, once its allowance runs out. Off by default. A cli's own allowPayAsYouGo replaces
    /// this one. An API doesn't need it: writing an api in the file is what lets it spend.
    /// </summary>
    public bool AllowPayAsYouGo { get; init; }
    /// <summary>
    /// How much of each plan window to keep for yourself, from 0 to 100 percent: a CLI stops once only this much is
    /// left, until the window starts over. 0 by default. A cli's own reservePercent replaces this one.
    /// </summary>
    public int ReservePercent { get; init; }
    /// <summary>How long one connection gets to answer before the next is tried.</summary>
    public int TimeoutSeconds { get; init; } = 300;
    /// <summary>How long a connection waits after a failure that reported no reset time.</summary>
    public int CooldownSeconds { get; init; } = 300;

    // Setting a provider records its position, so routes follow the file or object-initializer order. A second account
    // has a name of its own, which only ai.json can give.
    /// <summary>Gemini: the Antigravity CLI (agy) signed in with Google, and the Gemini API.</summary>
    public ProviderSettings? Gemini { get => Get<ProviderSettings>("gemini"); init => Add("gemini", "gemini", value); }
    /// <summary>Grok: Grok Build's CLI signed in with xAI, and the xAI API.</summary>
    public ProviderSettings? Grok { get => Get<ProviderSettings>("grok"); init => Add("grok", "grok", value); }
    /// <summary>OpenAI: the Codex CLI signed in with ChatGPT, and the OpenAI API.</summary>
    public ProviderSettings? OpenAI { get => Get<ProviderSettings>("openai"); init => Add("openai", "openai", value); }
    /// <summary>Claude: Claude Code signed in to a Claude plan, and the Claude API.</summary>
    public ProviderSettings? Claude { get => Get<ProviderSettings>("claude"); init => Add("claude", "claude", value); }
    /// <summary>GitHub Copilot: the Copilot CLI signed in to a Copilot plan. CLI only.</summary>
    public ProviderSettings? Copilot { get => Get<ProviderSettings>("copilot"); init => Add("copilot", "copilot", value); }
    /// <summary>Azure AI Foundry: a deployment's OpenAI-compatible API. API only.</summary>
    public ProviderSettings? AzureFoundry
    {
        get => Get<ProviderSettings>("azureFoundry");
        init => Add("azureFoundry", "azureFoundry", value);
    }
    /// <summary>
    /// Any other API that works like OpenAI's, such as OpenRouter, DeepSeek, Groq or Mistral, at the base URL in
    /// api.endpoint. API only.
    /// </summary>
    public ProviderSettings? OpenAICompatible
    {
        get => Get<ProviderSettings>("openaiCompatible");
        init => Add("openaiCompatible", "openaiCompatible", value);
    }
    /// <summary>Foundry Local: a model served on this machine.</summary>
    public LocalModelSettings? FoundryLocal
    {
        get => Get<LocalModelSettings>("foundryLocal");
        init => Add("foundryLocal", "foundryLocal", value);
    }
    /// <summary>Ollama: a model served on this machine.</summary>
    public LocalModelSettings? Ollama { get => Get<LocalModelSettings>("ollama"); init => Add("ollama", "ollama", value); }

    T? Get<T>(string name) where T : class => entries.FirstOrDefault(e => e.Name == name).Entry as T;

    ProviderSettings Add(string name, string provider, ProviderSettings? settings)
    {
        if (settings?.Cli == null && settings?.Api == null) throw new ArgumentException($"Configure cli or api for {name}.");
        return Record(name, settings, all => settings.Routes(name, provider, all));
    }

    LocalModelSettings Add(string name, string provider, LocalModelSettings? local) =>
        Record(name, local ?? throw new ArgumentException($"Give {name} a model."), _ => local.Routes(name, provider));

    T Record<T>(string name, T entry, Func<Settings, Route[]> routes) where T : notnull
    {
        if (entries.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new JsonException($"{name} is in the settings twice. Put a provider's cli and api in one entry, and " +
                "give a second account a name of its own.");
        entries.Add((name, entry, routes));
        return entry;
    }

    // API keys named as ${NAME} are taken out of a CLI's environment, so it uses its own sign-in.
    internal IReadOnlyList<string> KeyVariables =>
        keyVariables ??= Routes().SelectMany(route => Variables.Names(route.Key)).Distinct().ToArray();

    internal IReadOnlyList<Route> Routes()
    {
        if (entries.Count == 0) throw new ArgumentException("Configure at least one provider.");
        if (TimeoutSeconds is < 1 or > 86400 || CooldownSeconds is < 1 or > 31536000)
            throw new ArgumentException("Check timeoutSeconds and cooldownSeconds.");
        if (ReservePercent is < 0 or > 100) throw new ArgumentException("Set reservePercent from 0 to 100.");
        var routes = entries.SelectMany(e => e.Routes(this)).ToArray();
        return [.. routes.Where(r => !r.PayAsYouGo), .. routes.Where(r => r.PayAsYouGo)];
    }

    internal static Route Valid(Route route)
    {
        var id = route.Id;
        if (string.IsNullOrWhiteSpace(route.Model)) throw new ArgumentException($"Give {id} a model.");
        if (route.Model.Equals("auto", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Name the model {id} should use. \"auto\" is no longer supported.");
        // Effort reaches CLI arguments, so it must be a plain word.
        if (route.Effort is { } effort && !Regex.IsMatch(effort, "^[a-z0-9_-]+$") || route.MonthlyBudget < 0 ||
            route.Price is { } price && (price.Input < 0 || price.Output < 0 || price.CachedInput < 0))
            throw new ArgumentException($"Invalid configuration for {id}.");
        if (route.Mode == "api" && string.IsNullOrWhiteSpace(route.Key))
            throw new ArgumentException($"Give {id} a key, such as \"key\": \"${{MY_API_KEY}}\".");
        if (route.Workspace != null && route.Provider != "claude")
            throw new ArgumentException($"{id} has a workspace, which only Claude's api takes.");
        // Gemini's CLI keeps one Google sign-in per computer, in the system's keyring, so no folder holds another.
        if (route.Home != null && route.Provider == "gemini")
            throw new ArgumentException($"{id} has a home, but Gemini's CLI keeps one sign-in per computer.");
        if (route.ReservePercent is < 0 or > 100) throw new ArgumentException($"Set {id}'s reservePercent from 0 to 100.");
        if (route.BudgetResetsOn is < 1 or > 31)
            throw new ArgumentException($"Set {id}'s budgetResetsOn to a day of the month, from 1 to 31.");
        if (route.BudgetResetsOn != 1 && route.MonthlyBudget == null)
            throw new ArgumentException($"{id} has a budgetResetsOn, which is the day its monthlyBudget starts over. Give it a monthlyBudget too.");
        if (route.MonthlyBudget != null && !route.AllowPayAsYouGo)
            throw new ArgumentException(
                $"{id} has a monthlyBudget, which limits pay-as-you-go spending. Give it \"allowPayAsYouGo\": true too.");
        // Most providers don't say what a prompt cost, so without a price a budget would never fill up.
        if (route.MonthlyBudget != null && route.Price == null)
            throw new ArgumentException(
                $"{id} has a monthlyBudget, but Herrick.AI doesn't know what {route.Model} costs. Give it a price.");
        return route;
    }

    // Herrick.AI 1 settings, and what replaced each, so an old ai.json says exactly what to change.
    static void Outdated(JsonElement element, string path, List<string> changes)
    {
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            var at = path.Length == 0 ? property.Name : path + "." + property.Name;
            // A variable's name is safe to repeat. Anything else, such as a key put there by mistake, is not.
            var name = property.Value.ValueKind == JsonValueKind.String &&
                Regex.IsMatch(property.Value.GetString()!, "^[A-Za-z_][A-Za-z0-9_]*$") ? property.Value.GetString() : "NAME";
            var change = property.Name.ToLowerInvariant() switch
            {
                "allowmetered" => "rename it to allowPayAsYouGo",
                "metered" => "remove it. allowPayAsYouGo decides what may cost money",
                "keyenv" => $"replace it with \"key\": \"${{{name}}}\"",
                "endpointenv" => $"replace it with \"endpoint\": \"${{{name}}}\"",
                "local" when path.ToLowerInvariant() is "ollama" or "foundrylocal" =>
                    $"move what is inside it up into {path}, beside model",
                "local" => "rename it to cli",
                _ => null
            };
            if (change != null) changes.Add($"{at}: {change}.");
            else Outdated(property.Value, at, changes);
        }
    }
}

/// <summary>A provider with a CLI and an API, such as Claude. Configure "cli", "api" or both.</summary>
/// <param name="Model">The model both ask for, unless one names its own.</param>
/// <param name="Effort">A reasoning level such as "low" or "high". Leave it out for the provider's default.</param>
/// <param name="Cli">The provider's CLI, signed in to your plan.</param>
/// <param name="Api">The provider's cloud API.</param>
/// <param name="Price">The model's price, when Herrick.AI doesn't know it, for the costs the provider doesn't report.</param>
public sealed record ProviderSettings(string Model, string? Effort = null, CliSettings? Cli = null,
    ApiSettings? Api = null, Price? Price = null)
{
    internal Route[] Routes(string name, string provider, Settings settings)
    {
        var routes = new List<Route>();
        if (Cli is { } cli)
            routes.Add(new(provider, "cli", cli.Model ?? Model, cli.Effort ?? Effort,
                cli.AllowPayAsYouGo ?? settings.AllowPayAsYouGo, CliPath: cli.CliPath,
                Price: cli.Price ?? Price ?? Prices.Of(cli.Model ?? Model), MonthlyBudget: cli.MonthlyBudget,
                ReservePercent: cli.ReservePercent ?? settings.ReservePercent, BudgetResetsOn: cli.BudgetResetsOn ?? 1)
                { Name = name, Home = cli.Home });
        if (Api is { } api)
            routes.Add(new Route(provider, "api", api.Model ?? Model, api.Effort ?? Effort,
                api.AllowPayAsYouGo ?? true, Endpoint: api.Endpoint,
                Price: api.Price ?? Price ?? Prices.Of(api.Model ?? Model), MonthlyBudget: api.MonthlyBudget,
                BudgetResetsOn: api.BudgetResetsOn ?? 1) { Name = name, Key = api.Key, Workspace = api.Workspace });
        return routes.Select(Settings.Valid).ToArray();
    }
}

/// <summary>A provider's CLI, signed in to your plan. A setting here replaces the provider's, or the file's.</summary>
/// <param name="CliPath">The CLI to run, when it isn't the usual one on the PATH. It may hold ${NAME}.</param>
/// <param name="Model">This CLI's own model.</param>
/// <param name="Effort">This CLI's own reasoning level.</param>
/// <param name="ReservePercent">How much of each plan window to keep for yourself, from 0 to 100 percent.</param>
/// <param name="AllowPayAsYouGo">Keep going on the plan's paid overage, once its allowance runs out.</param>
/// <param name="MonthlyBudget">The most the paid overage may cost in a budget month, in US dollars.</param>
/// <param name="Price">This CLI's own price.</param>
/// <param name="BudgetResetsOn">
/// The day of the month its budget month starts, from 1 to 31, at local midnight: the 1st unless set. A shorter month
/// starts it on its last day.
/// </param>
/// <param name="Home">
/// The folder the CLI keeps its sign-in in, for another account than the usual one, such as a second Claude plan. Sign
/// in to it once with the CLI's own variable set to it: CLAUDE_CONFIG_DIR for Claude Code, CODEX_HOME for Codex,
/// GROK_HOME for Grok or COPILOT_HOME for Copilot. Gemini's CLI has one sign-in per computer. It may hold ${NAME}.
/// </param>
public sealed record CliSettings(string? CliPath = null, string? Model = null, string? Effort = null,
    int? ReservePercent = null, bool? AllowPayAsYouGo = null, decimal? MonthlyBudget = null, Price? Price = null,
    int? BudgetResetsOn = null, string? Home = null);

/// <summary>
/// A cloud API, which may charge for any prompt. Writing it in the file lets it spend, after every plan and local
/// model has had its turn, whatever the file's allowPayAsYouGo says. A setting here replaces the provider's.
/// </summary>
/// <param name="Key">The API key. Write "${NAME}" to read it from that environment variable, so it stays out of the file.</param>
/// <param name="Endpoint">
/// The API's URL. Azure AI Foundry needs one, ending in /openai/v1/, and an OpenAI-compatible API its base URL, such
/// as https://openrouter.ai/api/v1. It may hold ${NAME}.
/// </param>
/// <param name="Model">This API's own model. For Azure AI Foundry, the deployment's name.</param>
/// <param name="Effort">This API's own reasoning level.</param>
/// <param name="AllowPayAsYouGo">On unless set to false, which keeps this API in the file without using it.</param>
/// <param name="MonthlyBudget">
/// The most it may spend in a budget month, in US dollars. It needs a price unless Herrick.AI knows the model's.
/// The client must be told what was spent: Herrick.AI.Desktop does that.
/// </param>
/// <param name="Price">This API's own price.</param>
/// <param name="Workspace">
/// Claude's API only: the workspace to use, such as "wrkspc_01...", for a key that isn't scoped to one. It may hold
/// ${NAME}.
/// </param>
/// <param name="BudgetResetsOn">
/// The day of the month its budget month starts, from 1 to 31, at local midnight, such as the day a monthly credit
/// arrives. The 1st unless set. A shorter month starts it on its last day.
/// </param>
public sealed record ApiSettings(string Key, string? Endpoint = null, string? Model = null, string? Effort = null,
    bool? AllowPayAsYouGo = null, decimal? MonthlyBudget = null, Price? Price = null, string? Workspace = null,
    int? BudgetResetsOn = null);

/// <summary>A model served on this machine, by Ollama or Foundry Local. Prompts stay here, and cost nothing.</summary>
/// <param name="Model">The model to ask for, such as "qwen3-vl:8b". It must be installed.</param>
/// <param name="Endpoint">The server's URL, when it isn't the usual one. It must be on this machine. It may hold ${NAME}.</param>
/// <param name="CliPath">Foundry Local only: its CLI, when it isn't on the PATH. Without an endpoint, it finds the server.</param>
public sealed record LocalModelSettings(string Model, string? Endpoint = null, string? CliPath = null)
{
    internal Route[] Routes(string name, string provider) =>
        [Settings.Valid(new(provider, "local", Model, CliPath: CliPath, Endpoint: Endpoint) { Name = name })];
}
