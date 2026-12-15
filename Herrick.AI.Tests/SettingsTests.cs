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
    public async Task ProvidersAndModesFollowTheirJsonOrder()
    {
        var attempts = await Skips(new(Settings.Load(Write("""
            {
              "gemini": { "model": "a", "api": { "keyEnv": "KEY", "metered": false }, "local": {} },
              "claude": { "model": "b", "api": { "keyEnv": "KEY" }, "local": {} },
              "openai": { "model": "c", "api": { "keyEnv": "KEY" }, "local": {} }
            }
            """))));
        Assert.True(attempts.Select(a => a.Id).SequenceEqual(["gemini-api", "gemini-local", "claude-api",
            "claude-local", "openai-api", "openai-local"]),
            "Providers follow their JSON position and omitted providers are never tried");
        Assert.True(attempts.Count(a => a.Status == "billing disabled") == 2, "Default spending policy skips metered APIs");

        attempts = await Skips(new(Settings.Load(Write("""
            {
              "gemini": { "model": "a", "local": {} },
              "openai": { "model": "b", "api": { "keyEnv": "KEY" } },
              "grok": { "model": "c", "local": {} }
            }
            """))));
        Assert.True(attempts.Select(a => a.Id).SequenceEqual(["gemini-local", "openai-api", "grok-local"]),
            "Top-to-bottom JSON order applies across CLI and API connections");

        attempts = await Skips(new(Settings.Load(Write("""
            {
              "grok": { "model": "a", "local": {}, "api": { "keyEnv": "KEY", "metered": false } },
              "gemini": { "model": "b", "api": { "keyEnv": "KEY", "metered": false }, "local": {} }
            }
            """))));
        Assert.True(attempts.Select(a => a.Id).SequenceEqual(["grok-local", "grok-api", "gemini-api", "gemini-local"]),
            "Moving providers and modes in JSON changes their attempt sequence");
    }

    [Fact]
    public async Task SharedSettingsOverridesAndSafeDefaults()
    {
        var settings = Settings.Load(Write("""
            {
              "timeoutSeconds": 7,
              "openai": {
                "model": "shared",
                "api": { "keyEnv": "TEST_KEY" },
                "local": { "model": "custom", "effort": "high" }
              },
              "claude": { "model": "shared", "effort": "low", "local": {} }
            }
            """));
        var seen = new List<Route>();
        var attempts = await Skips(new(settings) { CanUse = r => { seen.Add(r); return false; } });
        Assert.True(settings.TimeoutSeconds == 7 && !settings.AllowMetered &&
            attempts[0] is { Model: "shared", Effort: null, Status: "billing disabled", Metered: true } &&
            seen is [{ Model: "custom", Effort: "high", Metered: false },
                { Model: "shared", Effort: "low", Id: "claude-local" }],
            "Shared settings, overrides, omitted modes and safe defaults");
    }

    [Fact]
    public async Task PricesAndBudgetsAreRead()
    {
        var settings = Settings.Load(Write("""
            {
              "openai": { "model": "gpt", "price": { "input": 2, "output": 10, "cachedInput": 0.5 },
                "api": { "keyEnv": "KEY", "monthlyBudget": 149.80 } },
              "ollama": { "model": "llama", "price": { "input": 2, "output": 10 },
                "local": { "price": { "input": 1, "output": 1 } } },
              "claude": { "model": "opus", "api": { "keyEnv": "KEY" } }
            }
            """));
        // Availability lists every connection without sending anything.
        var routes = (await new HerrickAI(settings).GetAvailabilityAsync()).Select(a => a.Route).ToArray();
        Assert.True(routes is [
                { Id: "openai-api", Metered: true, MonthlyBudget: 149.80m, Price: { Input: 2, Output: 10, CachedInput: 0.5m } },
                { Id: "ollama-local", MonthlyBudget: null, Price: { Input: 1, Output: 1, CachedInput: null } },
                { Id: "claude-api", MonthlyBudget: null, Price: null }],
            "Prices per million tokens and a monthly budget in dollars, with a mode's price over the provider's");
    }

    [Theory]
    [InlineData("""{"grok":{"model":"a","local":{}},"grok":{"model":"b","local":{}}}""", "Reject duplicate provider")]
    [InlineData("""{"unknown":{"model":"a","local":{}}}""", "Reject unknown provider")]
    [InlineData("""{"azureFoundry":{"model":"a","local":{}}}""", "Reject local Foundry")]
    [InlineData("""{"azureFoundry":{"model":"a","api":{"keyEnv":"KEY"}}}""", "Require Foundry endpoint")]
    [InlineData("""{"openai":{"model":"a","api":{}}}""", "Require API key variable")]
    [InlineData("""{"gemini":{"model":"a","local":{"enabld":false}}}""", "Reject misspelled setting")]
    [InlineData("""{"gemini":{"model":"a","enabled":false,"local":{}}}""", "Reject removed provider enabled setting")]
    [InlineData("""{"gemini":{"model":"a","local":{"enabled":true}}}""", "Reject removed local enabled setting")]
    [InlineData("""{"gemini":{"model":"a","api":{"keyEnv":"KEY","enabled":false}}}""", "Reject removed API enabled setting")]
    [InlineData("""{"routes":[{"id":"old","provider":"openai","mode":"local","model":"a","effort":"low","funding":"included"}]}""", "Reject route arrays")]
    [InlineData("""{"gemini":{"model":"a","local":{}},"routes":[]}""", "Reject route arrays alongside providers")]
    [InlineData("""{"routing":"random","gemini":{"model":"a","local":{}}}""", "Reject removed routing strategies")]
    [InlineData("""{"gemini":{"model":"a","local":{"order":1}}}""", "Reject removed numeric priorities")]
    [InlineData("""{"gemini":{"model":"a","local":{"funding":"free"}}}""", "Reject removed funding setting")]
    [InlineData("""{"gemini":{"model":"a","effort":"high; rm","local":{}}}""", "Reject effort that is not a plain word")]
    [InlineData("""{"openai":{"model":"a","price":{"input":1,"output":1},"api":{"keyEnv":"KEY","monthlyBudget":-1}}}""", "Reject a negative budget")]
    [InlineData("""{"openai":{"model":"a","api":{"keyEnv":"KEY","monthlyBudget":5}}}""", "Reject a budget without a price to count it")]
    [InlineData("""{"openai":{"model":"a","price":{"input":-1,"output":1},"local":{}}}""", "Reject a negative price")]
    [InlineData("""{"openai":{"model":"a","local":{"price":{"input":1}}}}""", "Reject a price without an output price")]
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
        File.WriteAllText(path, """{ "gemini": { "model": "test-model", "local": {} } }""");
        Assert.True(new ServiceCollection().AddHerrickAI(path).Any(d => d.ImplementationInstance is HerrickAI),
            "AddHerrickAI reads a settings file");
        Assert.ThrowsAny<FileNotFoundException>(() => new ServiceCollection().AddHerrickAI(Path.Combine(Folder, "missing.json")));
    }
}
