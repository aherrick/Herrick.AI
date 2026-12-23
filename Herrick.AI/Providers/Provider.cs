using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// One connection's protocol: a prompt in, a reply out. The client keeps cooldowns and allowances, so providers hold no
/// state, apart from what never changes, such as how much a Claude model can write. ChatGPT also keeps the chat its
/// next prompt continues.
/// Optional abilities: <see cref="IQuotaCheck"/> and <see cref="IBatchApi"/>.
/// </summary>
internal abstract class Provider(Route route)
{
    public Route Route { get; } = route;
    protected string Model => Route.Model;
    protected string? Effort => Route.Effort;
    /// <summary>The CLI path in the settings, with any ${NAME} filled in, or null for the usual one.</summary>
    protected string? CliPath => Variables.Expand(Route.CliPath) is { Length: > 0 } path ? path : null;
    /// <summary>The endpoint in the settings, with any ${NAME} filled in, or null for the usual one.</summary>
    protected string? Endpoint => Variables.Expand(Route.Endpoint) is { Length: > 0 } url ? url : null;
    /// <summary>The folder the CLI keeps its sign-in in, with any ${NAME} filled in, or null for the usual one.</summary>
    protected string? Home => Variables.Expand(Route.Home) is { Length: > 0 } home ? home : null;

    /// <summary>The CLI's own variable for its folder, set to the route's home, or nothing for the usual folder.</summary>
    protected Dictionary<string, string>? HomeIn(string variable) => Home is { } home ? new() { [variable] = home } : null;

    /// <summary>
    /// Held by the prompt being answered, when the provider takes one at a time. The others wait for it, and only then
    /// does their time to answer start.
    /// </summary>
    public virtual SemaphoreSlim? Turn => null;

    public abstract Task<Reply> SendAsync(Call call, CancellationToken ct);

    /// <summary>Every supported connection, by provider key and mode.</summary>
    public static Provider Create(Route route) => (route.Provider, route.Mode) switch
    {
        ("openai", "api") => new OpenAIApi(route),
        ("openai", "cli") => new CodexCli(route),
        ("claude", "api") => new ClaudeApi(route),
        ("claude", "cli") => new ClaudeCli(route),
        ("gemini", "api") => new GeminiApi(route),
        ("gemini", "cli") => new GeminiCli(route),
        ("grok", "api") => new GrokApi(route),
        ("grok", "cli") => new GrokCli(route),
        ("copilot", "cli") => new CopilotCli(route),
        ("chatgpt", "browser") => new ChatGPTBrowser(route),
        ("azureFoundry", "api") => new AzureFoundryApi(route),
        ("openaiCompatible", "api") => new OpenAICompatibleApi(route),
        ("ollama", "local") => new OllamaServer(route),
        ("foundryLocal", "local") => new FoundryLocalServer(route),
        _ => throw new ArgumentException($"{route.Provider} has no {route.Mode} connection.")
    };
}

/// <summary>Reads what a connection has left without sending a prompt, so the check uses no allowance.</summary>
internal interface IQuotaCheck
{
    /// <summary>Null when nothing usable is reported.</summary>
    Task<Quota?> ReadQuotaAsync(Call call, CancellationToken ct);
}

/// <summary>A cloud API reached with a key. Its rate-limit headers report allowance, and it can stream its answer.</summary>
internal abstract class ApiProvider(Route route) : Provider(route)
{
    protected abstract string Url(Call call);
    public abstract (string Name, string Value)[] Headers(string key);
    /// <summary>The request. When the call streams, it asks for a stream.</summary>
    public abstract Task<object> BodyAsync(Call call, CancellationToken ct);
    public abstract Reply Parse(JsonNode doc);
    /// <summary>Reads this API's stream for one attempt.</summary>
    protected abstract Streamed NewStream();

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct) =>
        await AnswerAsync(call, await BodyAsync(call, ct), Parse, ct);

    /// <summary>
    /// Sends one request and parses its answer: to the API, or with batch on, to its batch service as a batch of one,
    /// which costs half as much and can take hours.
    /// </summary>
    protected async Task<Reply> AnswerAsync(Call call, object body, Func<JsonNode, Reply> parse, CancellationToken ct) =>
        Route.Batch && this is IBatchApi batch
            ? parse(await BatchCall.AnswerAsync(call, batch, body, Headers(call.Key), ct))
            : await call.PostAsync(Url(call), body, parse, call.Streams ? NewStream() : null, ct, Headers(call.Key));

    /// <summary>Joins a reply's text blocks, leaving out thinking.</summary>
    protected static string TextOf(JsonNode? blocks) => string.Concat(blocks?.AsArray()
        .Where(b => b?["thought"]?.GetValue<bool>() != true)
        .Select(b => b?["text"]?.GetValue<string>()) ?? []);
}

/// <summary>A model server on this machine. Its endpoint must be a loopback address, and it never gets a key.</summary>
internal abstract class LocalServer : Provider
{
    protected LocalServer(Route route) : base(route)
    {
        if (route.Endpoint != null && Server(Endpoint) == null)
            throw new ArgumentException($"{route.Id} needs an endpoint on this machine, such as http://localhost:11434.");
    }

    /// <summary>The server's base URL, or null unless the endpoint is a loopback HTTP(S) URL.</summary>
    protected static string? Server(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme is "http" or "https" &&
        uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" && uri.AbsolutePath.TrimEnd('/') is "" or "/v1"
            ? uri.GetLeftPart(UriPartial.Authority) : null;
}
