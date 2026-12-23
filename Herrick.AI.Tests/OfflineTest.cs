using System.Net;

namespace Herrick.AI.Tests;

/// <summary>
/// What every test shares: a temporary folder, a stub for HTTP, a clock to move, and connections that use a fake
/// API key or the fake CLI. Nothing reaches a real provider.
/// </summary>
public abstract class OfflineTest : IDisposable
{
    /// <summary>The environment variable that holds the fake API key.</summary>
    protected const string Key = "HERRICK_AI_OFFLINE_DUMMY";
    /// <summary>The environment variable that holds the fake Foundry endpoint.</summary>
    protected const string Url = "HERRICK_AI_OFFLINE_URL";
    /// <summary>When set to a file, the fake CLI writes down what it was sent.</summary>
    protected const string Trace = "HERRICK_AI_PROMPT_TRACE";
    /// <summary>An OpenAI Responses answer of "hello", with 10 tokens in and 4 out.</summary>
    protected const string Good = """{"status":"completed","model":"reported","output":[{"type":"message","content":[{"type":"output_text","text":"hello"}]}],"usage":{"input_tokens":10,"output_tokens":4}}""";

    static OfflineTest()
    {
        Environment.SetEnvironmentVariable(Key, "offline");
        Environment.SetEnvironmentVariable(Url, "https://stub.invalid/openai/v1/");
        // The CLIs the tests start are copies of this program, and this tells them to act as one. This program
        // looked for it when it started, before it was set, so it runs the tests.
        Environment.SetEnvironmentVariable(FakeCli.Fixture, FakeCli.On);
        // With any of these set, Claude Code would bill an API key or a cloud account instead of the plan.
        foreach (var name in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
            "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY" })
            Environment.SetEnvironmentVariable(name, null);
    }

    /// <summary>A new, empty folder for each test.</summary>
    protected string Folder { get; } = Directory.CreateTempSubdirectory("herrick-ai-test-").FullName;

    readonly Dictionary<string, string?> variables = [];

    /// <summary>Sets an environment variable until the test ends, when it's put back as it was.</summary>
    protected void SetVariable(string name, string? value)
    {
        variables.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>An image file in the test's folder. Its bytes matter only to a test that names them.</summary>
    protected string Photo(string name, byte[]? bytes = null)
    {
        var path = Path.Combine(Folder, name);
        File.WriteAllBytes(path, bytes ?? [1, 2, 3]);
        return path;
    }

    public void Dispose()
    {
        foreach (var (name, value) in variables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
        // A CLI that was just stopped can hold a file a moment longer. A leftover temp folder does no harm.
        try { Directory.Delete(Folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    protected record House(string Color);
    protected enum HouseStyle { Modern, Traditional }
    protected record Neighborhood(House[] Houses, string? Note, HouseStyle Style);

    /// <summary>A clock the test sets, in a time zone the test picks.</summary>
    protected sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time = DateTimeOffset.UtcNow;
        public TimeZoneInfo Zone = TimeZoneInfo.Local;
        // A time zone's own clock is turned back into UTC, as the system's is.
        public override DateTimeOffset GetUtcNow() => Time.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    /// <summary>Answers HTTP requests in place of the providers, and counts them.</summary>
    protected sealed class Stub(Func<HttpRequestMessage, string, HttpResponseMessage> respond, bool models = true)
        : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            // Claude's API first asks the Models API how much its model can write. Unless a test answers that itself,
            // the stub answers as Anthropic does, and doesn't count it.
            if (models && req.Method == HttpMethod.Get && req.RequestUri is { Host: "api.anthropic.com" } uri &&
                uri.AbsolutePath.StartsWith("/v1/models/", StringComparison.Ordinal))
                return Ok("""{"type":"model","max_tokens":128000}""");
            Calls++;
            return respond(req, req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct));
        }
    }

    protected static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>How a setting names an environment variable: ${NAME}.</summary>
    protected static string Var(string name) => "${" + name + "}";

    /// <summary>An API connection with the fake key. It runs unless allowPayAsYouGo is false.</summary>
    protected static ProviderSettings Api(bool? allowPayAsYouGo = true, string? endpoint = null) =>
        new("test-model", "low", Api: [new(Var(Key), endpoint, AllowPayAsYouGo: allowPayAsYouGo)]);

    /// <summary>A CLI connection whose CLI is the fake one.</summary>
    protected static ProviderSettings Cli() => new("test-model", "low", Cli: [new(FakeCli.Exe)]);
}
