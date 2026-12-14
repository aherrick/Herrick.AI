using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// One connection's protocol: a prompt in, a reply out, nothing remembered. The client keeps cooldowns and
/// allowances, so providers hold no state. Optional abilities: <see cref="IQuotaCheck"/> and <see cref="IBatchApi"/>.
/// </summary>
internal abstract class Provider(Route route)
{
    public Route Route { get; } = route;
    protected string Model => Route.Model;
    protected string? Effort => Route.Effort;

    public abstract Task<Reply> SendAsync(Call call, CancellationToken ct);

    /// <summary>Every supported connection, by provider key and mode.</summary>
    public static Provider Create(Route route) => (route.Provider, route.Mode) switch
    {
        ("openai", "api") => new OpenAIApi(route),
        ("openai", "local") => new CodexCli(route),
        ("claude", "api") => new ClaudeApi(route),
        ("claude", "local") => new ClaudeCli(route),
        ("gemini", "api") => new GeminiApi(route),
        ("gemini", "local") => new GeminiCli(route),
        ("grok", "api") => new GrokApi(route),
        ("grok", "local") => new GrokCli(route),
        ("azureFoundry", "api") => new AzureFoundryApi(route),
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

/// <summary>A cloud API reached with a key from an environment variable. Its rate-limit headers report allowance.</summary>
internal abstract class ApiProvider(Route route) : Provider(route)
{
    protected abstract string Url(Call call);
    public abstract (string Name, string Value)[] Headers(string key);
    public abstract Task<object> BodyAsync(Call call, CancellationToken ct);
    public abstract Reply Parse(JsonNode doc);

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct) =>
        await call.PostAsync(Url(call), await BodyAsync(call, ct), Parse, ct, Headers(call.Key));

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
        if (route.Endpoint != null && Server(route.Endpoint) == null)
            throw new ArgumentException("A local model server needs a loopback HTTP(S) URL.");
    }

    /// <summary>The server's base URL, or null unless the endpoint is a loopback HTTP(S) URL.</summary>
    protected static string? Server(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback && uri.Scheme is "http" or "https" &&
        uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" && uri.AbsolutePath.TrimEnd('/') is "" or "/v1"
            ? uri.GetLeftPart(UriPartial.Authority) : null;
}
