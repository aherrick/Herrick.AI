using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Herrick.AI.Tests;

/// <summary>Reading ai.json: the order it gives, its defaults, what it refuses, and registering a client.</summary>
public class SettingsTests : OfflineTest
{
    string Write(string json)
    {
        var path = Path.Combine(Folder, "ai.json");
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>The attempts of a client that may send nothing, which shows the order it would try.</summary>
    static async Task<IReadOnlyList<Attempt>> Skips(HerrickAI client)
    {
        // Refusing every connection means nothing reaches a provider, even with real keys in the environment.
        client.CanUse ??= _ => false;
        return (await Assert.ThrowsAnyAsync<UnavailableException>(() => client.QueryAsync("order"))).Attempts;
    }

    [Fact]
    public void TheSampleSettingsLoad() => _ = new HerrickAI(Settings.Load(Path.Combine(AppContext.BaseDirectory, "ai.json")));

    [Fact]
    public async Task ChatGPTIsAPlanInEdge()
    {
        var settings = Settings.Load(Write("""
            { "chatgpt": { "model": "gpt-6.3-astra", "effort": "high", "extension": "C:\\EdgeChat\\Extension" } }
            """));
        var route = (await new HerrickAI(settings).GetAvailabilityAsync()).Single().Route;
        Assert.True(route is { Id: "chatgpt-browser", Provider: "chatgpt", Mode: "browser", Model: "gpt-6.3-astra",
            Effort: "high", PayAsYouGo: false, Home: "C:\\EdgeChat\\Extension" },
            "ChatGPT answers in Edge through the extension in its folder, and never bills as an API would");
    }

    [Fact]
    public async Task PlansGoFirstInFileOrderThenPayAsYouGo()
    {
        var attempts = await Skips(new(Settings.Load(Write("""
            {
              "gemini": { "model": "a", "api": { "key": "${KEY}", "allowPayAsYouGo": true }, "cli": {} },
              "claude": { "model": "b", "api": { "key": "${KEY}", "allowPayAsYouGo": false }, "cli": {} },
              "ollama": { "model": "d" },
              "openai": { "model": "c", "api": { "key": "${KEY}" }, "cli": {} }
            }
            """))));
        Assert.True(attempts.Select(a => a.Id).SequenceEqual(["gemini-cli", "claude-cli", "ollama", "openai-cli",
            "gemini-api", "claude-api", "openai-api"]),
            "CLIs and local models go first and APIs last, each in file order, and omitted providers are never tried");
        Assert.True(attempts.Where(a => a.Status == "pay-as-you-go not allowed").Select(a => a.Id)
                .SequenceEqual(["claude-api"]),
            "An API in the file may spend, though the file doesn't allow pay-as-you-go, unless it says false itself");

        attempts = await Skips(new(Settings.Load(Write("""
            {
              "grok": { "model": "a", "api": { "key": "${KEY}" }, "cli": {} },
              "gemini": { "model": "b", "cli": {}, "api": { "key": "${KEY}" } }
            }
            """))));
        Assert.True(attempts.Select(a => a.Id).SequenceEqual(["grok-cli", "gemini-cli", "grok-api", "gemini-api"]),
            "Moving providers changes the order, and a provider's cli comes before its api wherever each is written");
    }

    [Fact]
    public async Task EachCliOrApiInAListIsItsOwnConnection()
    {
        var settings = Settings.Load(Write("""
            {
              "claude": {
                "model": "a",
                "cli": [{}, { "home": "${SECOND_HOME}", "model": "b" }],
                "api": [{ "key": "${KEY}" }, { "key": "${KEY_2}" }]
              },
              "openaiCompatible": { "model": "c", "api": [
                { "key": "${KEY}", "endpoint": "https://x.invalid/v1" },
                { "key": "${KEY_2}", "endpoint": "https://y.invalid/v1", "model": "d" }
              ] },
              "ollama": { "model": "e" }
            }
            """));
        var seen = new List<Route>();
        var attempts = await Skips(new(settings) { CanUse = r => { seen.Add(r); return false; } });
        Assert.True(attempts.Select(a => $"{a.Id} {a.Model}").SequenceEqual(["claude-cli a", "claude-cli-2 b", "ollama e",
                "claude-api a", "claude-api-2 a", "openaiCompatible-api c", "openaiCompatible-api-2 d"]),
            "Each cli and api in a list is its own connection, numbered after the first, in file order");
        Assert.True(seen[1] is { Provider: "claude", Home: "${SECOND_HOME}" } && seen[0].Home == null &&
            settings.Claude?.Cli?.Count == 2,
            "A cli's home is kept for when it runs");
    }

    [Fact]
    public async Task AClisHomeNamesIt()
    {
        const string Variable = "HERRICK_AI_TEST_HOME";
        SetVariable(Variable, Path.Combine(Folder, "accounts", "work") + Path.DirectorySeparatorChar);
        var attempts = await Skips(new(new Settings
        {
            Claude = new("a", Cli: [new(), new(Home: Var(Variable)), new(Home: Path.Combine(Folder, ".work")), new(),
                new(Home: Var("HERRICK_AI_UNSET_HOME"))])
        }));
        Assert.True(attempts.Select(a => a.Id).SequenceEqual(
                ["claude-cli", "claude-cli-work", "claude-cli-work-2", "claude-cli-2", "claude-cli-3"]),
            "A cli goes by its home's folder, and a number tells apart those that would share a name");
    }

    [Fact]
    public async Task SharedSettingsOverridesAndSafeDefaults()
    {
        var settings = Settings.Load(Write("""
            {
              "timeoutSeconds": 7,
              "openai": {
                "model": "shared",
                "api": { "key": "${TEST_KEY}" },
                "cli": { "model": "custom", "effort": "high" }
              },
              "claude": { "model": "shared", "effort": "low", "cli": {} }
            }
            """));
        var seen = new List<Route>();
        var attempts = await Skips(new(settings) { CanUse = r => { seen.Add(r); return false; } });
        Assert.True(settings.TimeoutSeconds == 7 && !settings.AllowPayAsYouGo && settings.ReservePercent == 0 &&
            attempts[^1] is { Id: "openai-api", Model: "shared", Effort: null, PayAsYouGo: true } &&
            attempts[^1].Status != "pay-as-you-go not allowed" &&
            seen.Take(2).ToArray() is [
                { Id: "openai-cli", Model: "custom", Effort: "high", PayAsYouGo: false, AllowPayAsYouGo: false },
                { Id: "claude-cli", Model: "shared", Effort: "low", ReservePercent: 0 }],
            "Shared settings, overrides, omitted connections and defaults: no plan overage, and the API may spend");
    }

    [Fact]
    public async Task PricesBudgetsAndReservesAreRead()
    {
        // The fake CLI stands in for Gemini's, whose allowance is checked.
        var settings = Settings.Load(Write($$"""
            {
              "reservePercent": 10,
              "openai": { "model": "gpt", "price": { "input": 2, "output": 10, "cachedInput": 0.5 },
                "api": { "key": "${KEY}", "monthlyBudget": 149.80, "budgetResetsOn": 14 } },
              "claude": { "model": "opus", "api": { "key": "${KEY}" },
                "cli": { "reservePercent": 25, "price": { "input": 1, "output": 1 } } },
              "azureFoundry": { "model": "gpt-6.1-sol", "api": { "key": "${KEY}", "endpoint": "https://x.invalid/openai/v1/" } },
              "ollama": { "model": "llama" },
              "gemini": { "model": "gemini", "cli": { "cliPath": {{JsonSerializer.Serialize(FakeCli.Exe)}} } }
            }
            """));
        // Availability lists every connection without sending anything.
        var routes = (await new HerrickAI(settings).GetAvailabilityAsync()).Select(a => a.Route).ToArray();
        Assert.True(routes is [
                { Id: "claude-cli", ReservePercent: 25, MonthlyBudget: null, BudgetResetsOn: 1,
                    Price: { Input: 1, Output: 1, CachedInput: null } },
                { Id: "ollama", Mode: "local", PayAsYouGo: false, ReservePercent: 0, Price: null },
                { Id: "gemini-cli", ReservePercent: 10, Price: null },
                { Id: "openai-api", PayAsYouGo: true, AllowPayAsYouGo: true, MonthlyBudget: 149.80m, BudgetResetsOn: 14,
                    ReservePercent: 0, Price: { Input: 2, Output: 10, CachedInput: 0.5m } },
                { Id: "claude-api", AllowPayAsYouGo: true, Price: null },
                { Id: "azureFoundry-api", Price: { Input: 2, Output: 10, CachedInput: 0.10m } }],
            "Prices per million tokens, a connection's over the provider's, known models' prices, budgets and reserves");
    }

    [Fact]
    public void ASettingThatNoLongerDoesAnythingStillLoads() =>
        _ = new HerrickAI(Settings.Parse("""{ "maxOutputTokens": 32000, "claude": { "model": "a", "cli": {} } }"""));

    [Fact]
    public void SettingsFromVersionOneSayWhatToChange()
    {
        var error = Assert.Throws<JsonException>(() => Settings.Load(Write("""
            {
              "allowMetered": false,
              "claude": { "model": "a", "local": {} },
              "ollama": { "model": "b", "local": { "endpoint": "http://localhost:11434" } },
              "azureFoundry": { "model": "c",
                "api": { "keyEnv": "FOUNDRY_KEY", "endpointEnv": "FOUNDRY_URL", "metered": true } },
              "grok": { "model": "d", "api": { "keyEnv": "xai-not a variable" } }
            }
            """)));
        Assert.True(new[] { "allowMetered: rename it to allowPayAsYouGo", "claude.local: rename it to cli",
                "ollama.local: move what is inside it up into ollama",
                "azureFoundry.api.keyEnv: replace it with \"key\": \"${FOUNDRY_KEY}\"",
                "azureFoundry.api.endpointEnv: replace it with \"endpoint\": \"${FOUNDRY_URL}\"",
                "azureFoundry.api.metered: remove it", "grok.api.keyEnv: replace it with \"key\": \"${NAME}\"" }
            .All(error.Message.Contains) && !error.Message.Contains("xai-not"),
            "An ai.json from Herrick.AI 1 lists every setting to change and how, without repeating what isn't a name");
    }

    [Fact]
    public async Task KeysComeFromVariablesOrTheFile()
    {
        var keys = new List<string?>();
        using var http = new HttpClient(new Stub((req, _) =>
        {
            keys.Add(req.Headers.Authorization?.Parameter);
            return new(HttpStatusCode.InternalServerError);
        }));
        var path = Path.Combine(Folder, "logs");
        // Comments and trailing commas are allowed.
        var client = new HerrickAI(Settings.Load(Write($$"""
            // Test settings.
            {
              "allowPayAsYouGo": true, // every API may run
              "logToFile": true,
              "logDirectory": {{JsonSerializer.Serialize(path)}},
              "grok": { "model": "a", "api": { "key": "${{{Key}}}" } },
              "openai": { "model": "b", "api": { "key": "literal-test-key" } },
              "claude": { "model": "c", "api": { "key": "${HERRICK_AI_UNSET_TEST_KEY}" } },
            }
            """)), http);
        var attempts = (await Assert.ThrowsAsync<UnavailableException>(() => client.QueryAsync("hi"))).Attempts;
        var route = (await client.GetAvailabilityAsync()).Single(a => a.Route.Id == "openai-api").Route;
        // A skip is known at once. What may cost money is sent after it, once nothing else can answer.
        Assert.True(keys.SequenceEqual(["offline", "literal-test-key"]) &&
            attempts.Select(a => $"{a.Id}:{a.Status}").SequenceEqual(
                ["claude-api:key unavailable", "grok-api:HTTP 500", "openai-api:HTTP 500"]),
            "A key is read from ${NAME} when it's needed, or written in the file, and a missing one skips its API");
        Assert.True(!route.ToString().Contains("literal-test-key") &&
            !JsonSerializer.Serialize(route).Contains("literal-test-key") &&
            !File.ReadAllText(client.LogPath!).Contains("literal-test-key"),
            "A key never shows in a route, its JSON or the log");
    }

    [Theory]
    [InlineData("""{"grok":{"model":"a","cli":{}},"grok":{"model":"b","cli":{}}}""", "Reject duplicate provider")]
    [InlineData("""{"unknown":{"model":"a","cli":{}}}""", "Reject unknown provider")]
    [InlineData("""{"azureFoundry":{"model":"a","cli":{}}}""", "Reject a Foundry CLI")]
    [InlineData("""{"azureFoundry":{"model":"a","api":{"key":"${KEY}"}}}""", "Require Foundry endpoint")]
    [InlineData("""{"openaiCompatible":{"model":"a","cli":{}}}""", "Reject an OpenAI-compatible CLI")]
    [InlineData("""{"claude":{"model":"a","cli":{}},"Claude":{"model":"b","cli":{}}}""", "Reject a provider twice in any case")]
    [InlineData("""{"copilot":{"model":"a","api":{"key":"${KEY}"}}}""", "Reject an API its provider doesn't have")]
    [InlineData("""{"gemini":{"model":"a","cli":{"home":"x"}}}""", "Reject a home for Gemini's CLI, which has one sign-in")]
    [InlineData("""{"gemini":{"model":"a","cli":[{},{"home":"x"}]}}""", "Reject a home for Gemini's CLI in a list")]
    [InlineData("""{"claude":{"model":"a","cli":[]}}""", "Require a cli or api, which an empty list isn't")]
    [InlineData("""{"claude":{"model":"a","cli":[{},null]}}""", "Reject an empty item in a list")]
    [InlineData("""{"claude":{"model":"a","cli":[{},"x"]}}""", "Reject an item in a list that isn't an object")]
    [InlineData("""{"claude":{"model":"a","cli":[{},{"enabld":false}]}}""", "Reject a misspelled setting in a list")]
    [InlineData("""{"claudeWork":{"provider":"claude","model":"a","cli":{}}}""", "Reject an entry that isn't a provider")]
    [InlineData("""{"claude":{"model":"a","api":{"key":"${KEY}","home":"x"}}}""", "Reject a home on an API")]
    [InlineData("""{"openaiCompatible":{"model":"a","api":{"key":"${KEY}"}}}""", "Require an OpenAI-compatible endpoint")]
    [InlineData("""{"openai":{"model":"a","api":{}}}""", "Require an API key")]
    [InlineData("""{"openai":{"model":"a","api":{"key":" "}}}""", "Reject a blank API key")]
    [InlineData("""{"gemini":{"model":"a"}}""", "Require a cli or api")]
    [InlineData("""{"chatgpt":{"model":"chatgpt"}}""", "Require ChatGPT's extension folder")]
    [InlineData("""{"chatgpt":{"model":"chatgpt","extension":" "}}""", "Reject a blank extension folder")]
    [InlineData("""{"chatgpt":{"model":"chatgpt","extension":"x","cli":{}}}""", "Reject a cli for ChatGPT in Edge")]
    [InlineData("""{"gemini":{"model":"a","cli":{"enabld":false}}}""", "Reject misspelled setting")]
    [InlineData("""{"gemini":{"model":"a","enabled":false,"cli":{}}}""", "Reject removed provider enabled setting")]
    [InlineData("""{"gemini":{"model":"a","cli":{"enabled":true}}}""", "Reject removed cli enabled setting")]
    [InlineData("""{"gemini":{"model":"a","api":{"key":"${KEY}","enabled":false}}}""", "Reject removed API enabled setting")]
    [InlineData("""{"routes":[{"id":"old","provider":"openai","mode":"cli","model":"a","effort":"low","funding":"included"}]}""", "Reject route arrays")]
    [InlineData("""{"gemini":{"model":"a","cli":{}},"routes":[]}""", "Reject route arrays alongside providers")]
    [InlineData("""{"routing":"random","gemini":{"model":"a","cli":{}}}""", "Reject removed routing strategies")]
    [InlineData("""{"gemini":{"model":"a","cli":{"order":1}}}""", "Reject removed numeric priorities")]
    [InlineData("""{"gemini":{"model":"a","cli":{"funding":"free"}}}""", "Reject removed funding setting")]
    [InlineData("""{"gemini":{"model":"a","effort":"high; rm","cli":{}}}""", "Reject effort that is not a plain word")]
    [InlineData("""{"openai":{"model":"a","price":{"input":1,"output":1},"api":{"key":"${KEY}","allowPayAsYouGo":true,"monthlyBudget":-1}}}""", "Reject a negative budget")]
    [InlineData("""{"openai":{"model":"a","api":{"key":"${KEY}","allowPayAsYouGo":true,"monthlyBudget":5}}}""", "Reject a budget without a price to count it")]
    [InlineData("""{"openai":{"model":"gpt-6.1-sol","api":{"key":"${KEY}","allowPayAsYouGo":false,"monthlyBudget":5}}}""", "Reject a budget that pay-as-you-go doesn't allow")]
    [InlineData("""{"openai":{"model":"gpt-6.1-sol","api":{"key":"${KEY}","monthlyBudget":5,"budgetResetsOn":0}}}""", "Reject a reset day before the 1st")]
    [InlineData("""{"openai":{"model":"gpt-6.1-sol","api":{"key":"${KEY}","monthlyBudget":5,"budgetResetsOn":32}}}""", "Reject a reset day after the 31st")]
    [InlineData("""{"openai":{"model":"gpt-6.1-sol","api":{"key":"${KEY}","budgetResetsOn":14}}}""", "Reject a reset day without a budget")]
    [InlineData("""{"openai":{"model":"gpt-6.1-sol","budgetResetsOn":14,"api":{"key":"${KEY}","monthlyBudget":5}}}""", "Reject a reset day on the provider, where a budget can't be")]
    [InlineData("""{"openai":{"model":"a","price":{"input":-1,"output":1},"cli":{}}}""", "Reject a negative price")]
    [InlineData("""{"openai":{"model":"a","cli":{"price":{"input":1}}}}""", "Reject a price without an output price")]
    [InlineData("""{"claude":{"model":"a","cli":{"reservePercent":101}}}""", "Reject a reserve over 100%")]
    [InlineData("""{"reservePercent":-1,"claude":{"model":"a","cli":{}}}""", "Reject a negative reserve")]
    [InlineData("""{"claude":{"model":"a","api":{"key":"${KEY}","reservePercent":10}}}""", "Reject a reserve on an API")]
    [InlineData("""{"openai":{"model":"a","api":{"key":"${KEY}","workspace":"wrkspc_x"}}}""", "Reject a workspace on an API other than Claude's")]
    [InlineData("""{"grok":{"model":"a","api":{"key":"${KEY}","batch":true}}}""", "Reject batch on an API without a batch service")]
    [InlineData("""{"claude":{"model":"a","cli":{"batch":true}}}""", "Reject batch on a CLI")]
    [InlineData("""{"ollama":{"model":"auto"}}""", "Reject the removed auto model")]
    [InlineData("""{"foundryLocal":{"model":"AUTO","endpoint":"http://localhost:5272"}}""", "Reject auto in any case")]
    [InlineData("""{"ollama":{}}""", "Require a local model")]
    [InlineData("""{"ollama":{"model":"a","cli":{}}}""", "Reject a cli for a local model")]
    [InlineData("""{"ollama":{"model":"a","endpoint":"http://example.com:11434"}}""", "Reject a local server elsewhere")]
    [InlineData("[]", "Reject settings that aren't one object")]
    [InlineData("null", "Reject settings that are null")]
    public void BadSettingsAreRefused(string json, string reason)
    {
        var path = Write(json);
        var error = Record.Exception(() => new HerrickAI(Settings.Load(path)));
        Assert.True(error is JsonException or ArgumentException, reason);
    }

    [Fact]
    public void AddHerrickAIRegistersOneClient()
    {
        var services = new ServiceCollection();
        services.AddHerrickAI(new Settings { Gemini = Cli() });
        services.AddHerrickAI(new Settings { Grok = Cli() });
        Assert.True(services.Where(d => d.ServiceType == typeof(HerrickAI)).ToArray() is
            [{ Lifetime: ServiceLifetime.Singleton, ImplementationInstance: HerrickAI }],
            "AddHerrickAI registers one shared client, and a second call keeps the first");
        var path = Path.Combine(Folder, "injected.json");
        File.WriteAllText(path, """{ "gemini": { "model": "test-model", "cli": {} } }""");
        Assert.True(new ServiceCollection().AddHerrickAI(path).Any(d => d.ImplementationInstance is HerrickAI),
            "AddHerrickAI reads a settings file");
        Assert.ThrowsAny<FileNotFoundException>(() => new ServiceCollection().AddHerrickAI(Path.Combine(Folder, "missing.json")));
    }
}
