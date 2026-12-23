using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Herrick.AI;

/// <summary>
/// Your connections and limits, usually read from ai.json. What you have already paid for goes first, in the order
/// written: providers' clis and browsers top to bottom, and local models. APIs come after them, in the same order,
/// and each api in the file may spend. Leave a provider or connection out to never use it. A cli or api may be a list,
/// one for each account, such as two Claude plans.
/// </summary>
public sealed partial class Settings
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
    internal static readonly JsonDocumentOptions Document = new()
    {
        CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    // Herrick.AI.Desktop keeps its settings here, so an app without its own uses the computer's.
    static readonly string Shared = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Herrick.AI", "ai.json");

    readonly List<(string Name, Func<Settings, Route[]> Routes)> providers = [];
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
            throw new JsonException("Write the settings as one object, as in { \"claude\": { ... } }.");
        // A setting that no longer does anything is passed over, so a file written for an earlier version still loads.
        var root = JsonObject.Create(document.RootElement)!;
        var retired = root.Select(p => p.Key).Where(name => Retired.Contains(name, StringComparer.OrdinalIgnoreCase));
        foreach (var name in retired.ToArray()) root.Remove(name);
        return root.Deserialize<Settings>(Json) ?? throw new JsonException("Missing settings.");
    }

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

    // Setting a provider records its position, so routes follow the file or object-initializer order.
    /// <summary>Gemini: the Antigravity CLI (agy) signed in with Google, and the Gemini API.</summary>
    public ProviderSettings? Gemini { get; init => field = Add("gemini", value); }
    /// <summary>Grok: Grok Build's CLI signed in with xAI, and the xAI API.</summary>
    public ProviderSettings? Grok { get; init => field = Add("grok", value); }
    /// <summary>OpenAI: the Codex CLI signed in with ChatGPT, and the OpenAI API.</summary>
    public ProviderSettings? OpenAI { get; init => field = Add("openai", value); }
    /// <summary>Claude: Claude Code signed in to a Claude plan, and the Claude API.</summary>
    public ProviderSettings? Claude { get; init => field = Add("claude", value); }
    /// <summary>GitHub Copilot: the Copilot CLI signed in to a Copilot plan. CLI only.</summary>
    public ProviderSettings? Copilot { get; init => field = Add("copilot", value); }
    /// <summary>ChatGPT: chatgpt.com in your own Edge, through the EdgeChat extension. Browser only.</summary>
    public ChatGPTSettings? ChatGPT { get; init => field = Add("chatgpt", value); }
    /// <summary>Azure AI Foundry: a deployment's OpenAI-compatible API. API only.</summary>
    public ProviderSettings? AzureFoundry { get; init => field = Add("azureFoundry", value); }
    /// <summary>
    /// Any other API that works like OpenAI's, such as OpenRouter, DeepSeek, Groq or Mistral, at the base URL in
    /// api.endpoint. API only.
    /// </summary>
    public ProviderSettings? OpenAICompatible { get; init => field = Add("openaiCompatible", value); }
    /// <summary>Foundry Local: a model served on this machine.</summary>
    public LocalModelSettings? FoundryLocal { get; init => field = Add("foundryLocal", value); }
    /// <summary>Ollama: a model served on this machine.</summary>
    public LocalModelSettings? Ollama { get; init => field = Add("ollama", value); }

    ProviderSettings Add(string name, ProviderSettings? provider)
    {
        if (provider?.Cli is not { Count: > 0 } && provider?.Api is not { Count: > 0 })
            throw new ArgumentException($"Configure cli or api for {name}.");
        return Add(name, provider, settings => provider.Routes(name, settings));
    }

    LocalModelSettings Add(string name, LocalModelSettings? local) =>
        Add(name, local ?? throw new ArgumentException($"Give {name} a model."), _ => local.Routes(name));

    ChatGPTSettings Add(string name, ChatGPTSettings? chatgpt) =>
        Add(name, chatgpt ?? throw new ArgumentException($"Give {name} a model and an extension."),
            _ => chatgpt.Routes(name));

    T Add<T>(string name, T provider, Func<Settings, Route[]> routes)
    {
        if (providers.Any(p => p.Name == name))
            throw new JsonException($"{name} is in the settings twice. Put all its clis and apis in one entry.");
        providers.Add((name, routes));
        return provider;
    }

    // API keys named as ${NAME} are taken out of a CLI's environment, so it uses its own sign-in.
    internal IReadOnlyList<string> KeyVariables =>
        keyVariables ??= [.. Routes().SelectMany(route => Variables.Names(route.Key)).Distinct()];

    internal IReadOnlyList<Route> Routes()
    {
        if (providers.Count == 0) throw new ArgumentException("Configure at least one provider.");
        if (TimeoutSeconds is < 1 or > 86400 || CooldownSeconds is < 1 or > 31536000)
            throw new ArgumentException("Check timeoutSeconds and cooldownSeconds.");
        if (ReservePercent is < 0 or > 100) throw new ArgumentException("Set reservePercent from 0 to 100.");
        var routes = providers.SelectMany(p => p.Routes(this)).ToArray();
        return [.. routes.Where(r => !r.PayAsYouGo), .. routes.Where(r => r.PayAsYouGo)];
    }

    internal static Route Valid(Route route)
    {
        var id = route.Id;
        if (string.IsNullOrWhiteSpace(route.Model)) throw new ArgumentException($"Give {id} a model.");
        if (route.Model.Equals("auto", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Name the model {id} should use. \"auto\" is no longer supported.");
        // Effort reaches CLI arguments, so it must be a plain word.
        if (route.Effort is { } effort && !PlainWord().IsMatch(effort) || route.MonthlyBudget < 0 ||
            route.Price is { } price && (price.Input < 0 || price.Output < 0 || price.CachedInput < 0))
            throw new ArgumentException($"Invalid configuration for {id}.");
        if (route.Mode == "api" && string.IsNullOrWhiteSpace(route.Key))
            throw new ArgumentException($"Give {id} a key, such as \"key\": \"${{MY_API_KEY}}\".");
        if (route.Mode == "browser" && string.IsNullOrWhiteSpace(route.Home))
            throw new ArgumentException($"Give {id} the folder of the EdgeChat extension you loaded in Edge.");
        if (route.Workspace != null && route.Provider != "claude")
            throw new ArgumentException($"{id} has a workspace, which only Claude's api takes.");
        if (route.Batch && route.Provider is not ("openai" or "claude" or "gemini"))
            throw new ArgumentException($"{id} has batch on, which only OpenAI's, Claude's and Gemini's apis take.");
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

    [GeneratedRegex("^[a-z0-9_-]+$")]
    private static partial Regex PlainWord();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex VariableName();

    // Herrick.AI 1 settings, and what replaced each, so an old ai.json says exactly what to change.
    static void Outdated(JsonElement element, string path, List<string> changes)
    {
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            var at = path.Length == 0 ? property.Name : path + "." + property.Name;
            // A variable's name is safe to repeat. Anything else, such as a key put there by mistake, is not.
            var name = property.Value.ValueKind == JsonValueKind.String &&
                VariableName().IsMatch(property.Value.GetString()!) ? property.Value.GetString() : "NAME";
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
/// <param name="Cli">
/// The provider's CLI signed in to your plan, or one for each plan, such as two Claude plans, in the order to try them.
/// In ai.json, one object or a list.
/// </param>
/// <param name="Api">The provider's cloud API, or one for each key. In ai.json, one object or a list.</param>
/// <param name="Price">The model's price, when Herrick.AI doesn't know it, for the costs the provider doesn't report.</param>
public sealed record ProviderSettings(string Model, string? Effort = null,
    [property: JsonConverter(typeof(OneOrMore<CliSettings>))] IReadOnlyList<CliSettings>? Cli = null,
    [property: JsonConverter(typeof(OneOrMore<ApiSettings>))] IReadOnlyList<ApiSettings>? Api = null,
    Price? Price = null)
{
    // Each cli is a sign-in and each api a key.
    internal Route[] Routes(string name, Settings settings)
    {
        var clis = (Cli ?? []).Select(cli => new Route(name, "cli", cli.Model ?? Model, cli.Effort ?? Effort,
            cli.AllowPayAsYouGo ?? settings.AllowPayAsYouGo, CliPath: cli.CliPath,
            Price: cli.Price ?? Price ?? Prices.Of(cli.Model ?? Model), MonthlyBudget: cli.MonthlyBudget,
            ReservePercent: cli.ReservePercent ?? settings.ReservePercent, BudgetResetsOn: cli.BudgetResetsOn ?? 1)
            { Home = cli.Home });
        var apis = (Api ?? []).Select(api => new Route(name, "api", api.Model ?? Model, api.Effort ?? Effort,
            api.AllowPayAsYouGo ?? true, Endpoint: api.Endpoint,
            Price: api.Price ?? Price ?? Prices.Of(api.Model ?? Model), MonthlyBudget: api.MonthlyBudget,
            BudgetResetsOn: api.BudgetResetsOn ?? 1)
            { Key = api.Key, Workspace = api.Workspace, Batch = api.Batch });
        var taken = new HashSet<string>();
        return [.. clis.Concat(apis).Select(route => Settings.Valid(route with { Id = Id(route, taken) }))];
    }

    // An account goes by its home's folder, not its place in the list, so it's the same connection in every app's
    // settings. A number tells apart those that would share a name: claude-cli, claude-cli-work, claude-cli-2.
    static string Id(Route route, HashSet<string> taken)
    {
        var home = Path.TrimEndingDirectorySeparator(Variables.Expand(route.Home) ?? "");
        var name = Path.GetFileName(home).TrimStart('.') is { Length: > 0 } folder ? $"{route.Id}-{folder}" : route.Id;
        var id = name;
        for (var number = 2; !taken.Add(id); number++)
        {
            id = $"{name}-{number}";
        }
        return id;
    }
}

// A cli or api in ai.json is one object, or a list of them for more than one account.
sealed class OneOrMore<T> : JsonConverter<IReadOnlyList<T>> where T : class
{
    public override IReadOnlyList<T> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            return [JsonSerializer.Deserialize<T>(ref reader, options)!];
        var items = JsonSerializer.Deserialize<T?[]>(ref reader, options)!;
        if (items.Any(item => item == null)) throw new JsonException("Each cli or api in a list must be an object.");
        return items!;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<T> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToArray(), options);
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
/// The folder the CLI keeps its sign-in in, for another plan than the usual one, such as a second Claude plan. Sign in
/// to it once with the CLI's own variable set to it: CLAUDE_CONFIG_DIR for Claude Code, CODEX_HOME for Codex, GROK_HOME
/// for Grok or COPILOT_HOME for Copilot. Gemini's CLI has one sign-in per computer. It may hold ${NAME}. The folder's
/// name is part of the connection's, as in "claude-cli-work". Without a home, the CLI uses its usual sign-in, or the
/// folder its variable names when the app was started with it set.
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
/// <param name="Batch">
/// OpenAI's, Claude's and Gemini's APIs only: true to send each prompt to the API's batch service, at half the price.
/// Its answer can take minutes or hours, up to a day, and the prompt waits for it, so send more prompts at once.
/// </param>
public sealed record ApiSettings(string Key, string? Endpoint = null, string? Model = null, string? Effort = null,
    bool? AllowPayAsYouGo = null, decimal? MonthlyBudget = null, Price? Price = null, string? Workspace = null,
    int? BudgetResetsOn = null, bool Batch = false);

/// <summary>A model served on this machine, by Ollama or Foundry Local. Prompts stay here, and cost nothing.</summary>
/// <param name="Model">The model to ask for, such as "qwen3-vl:8b". It must be installed.</param>
/// <param name="Endpoint">The server's URL, when it isn't the usual one. It must be on this machine. It may hold ${NAME}.</param>
/// <param name="CliPath">Foundry Local only: its CLI, when it isn't on the PATH. Without an endpoint, it finds the server.</param>
public sealed record LocalModelSettings(string Model, string? Endpoint = null, string? CliPath = null)
{
    internal Route[] Routes(string name) => [Settings.Valid(new(name, "local", Model, CliPath: CliPath, Endpoint: Endpoint))];
}

/// <summary>ChatGPT at chatgpt.com in your own Edge, through the EdgeChat extension, one prompt at a time.</summary>
/// <param name="Model">
/// The model to choose on the page, by its name there: "gpt-6.3-astra" for GPT-6.3 Astra. "chatgpt" leaves the one that's
/// chosen.
/// </param>
/// <param name="Extension">
/// The EdgeChat extension's folder, the one loaded unpacked in edge://extensions. Herrick.AI writes its pair.js secret
/// there if it's missing. It may hold ${NAME}.
/// </param>
/// <param name="NewChat">
/// True to start a new chat for each prompt. Otherwise each prompt continues the chat the last answer came from, and
/// the one after a prompt that goes wrong starts a new chat.
/// </param>
/// <param name="Effort">
/// The effort to choose on the page: "low" for its Light, "medium", "high", or "xhigh" for its Extra High. Leave it out
/// for the one that's chosen.
/// </param>
public sealed record ChatGPTSettings(string Model, string Extension, bool NewChat = false, string? Effort = null)
{
    internal Route[] Routes(string name) =>
        [Settings.Valid(new(name, "browser", Model, Effort) { Home = Extension, NewChat = NewChat })];
}
