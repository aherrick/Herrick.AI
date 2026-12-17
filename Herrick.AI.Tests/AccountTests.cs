using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>
/// More than one plan of a provider: each cli in a list is its own connection, and each CLI signs in from its home.
/// </summary>
public class AccountTests : OfflineTest
{
    // Runs a test with the fake CLIs writing down the sign-in folders they were given, and returns what they wrote.
    async Task<JsonNode[]> Traced(Func<Task> test)
    {
        var trace = Path.Combine(Folder, "homes.txt");
        Environment.SetEnvironmentVariable(FakeCli.HomeTrace, trace);
        try { await test(); }
        finally { Environment.SetEnvironmentVariable(FakeCli.HomeTrace, null); }
        return File.Exists(trace) ? [.. File.ReadAllLines(trace).Select(line => JsonNode.Parse(line)!)] : [];
    }

    static CliSettings In(string home) => new(FakeCli.Exe, Home: home);

    [Fact]
    public async Task EachCliSignsInFromItsHome()
    {
        var image = Path.Combine(Folder, "house.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var (claude, codex, grok) = (Path.Combine(Folder, "claude-2"), Path.Combine(Folder, "codex-2"),
            Path.Combine(Folder, "grok-2"));
        var runs = await Traced(async () =>
        {
            await new HerrickAI(new() { Claude = new("test-model", "low", Cli: [In(claude)]) }).QueryAsync("hello");
            var openai = new HerrickAI(new() { OpenAI = new("test-model", "low", Cli: [In(codex)]) });
            await openai.QueryAsync("color?", [image]);
            await openai.GetAvailabilityAsync(refresh: true);
            var xai = new HerrickAI(new() { Grok = new("test-model", "low", Cli: [In(grok)]) });
            await xai.QueryAsync("hello");
            await xai.GetAvailabilityAsync(refresh: true);
        });
        bool Ran(string variable, string home, string args) =>
            runs.Any(run => (string?)run[variable] == home && ((string?)run["args"])!.StartsWith(args, StringComparison.Ordinal));
        Assert.True(Ran("claude", claude, "-p"), "Claude Code runs with its config folder as CLAUDE_CONFIG_DIR");
        Assert.True(Ran("codex", codex, "login") && Ran("codex", codex, "exec") && Ran("codex", codex, "app-server"),
            "Codex checks its sign-in, answers and reads its allowance with CODEX_HOME");
        Assert.True(Ran("grok", grok, "--no-memory") && Ran("grok", grok, "usage"),
            "Grok answers and reads its allowance with GROK_HOME");
        Assert.True(!runs.Any(run => new[] { "claude", "codex", "grok" }.Count(name => run[name] is not null &&
                new[] { claude, codex, grok }.Contains((string?)run[name])) > 1),
            "No CLI gets another's folder");
    }

    [Fact]
    public async Task ASecondClaudePlanAnswersWhenTheFirstCant()
    {
        var second = Path.Combine(Folder, "claude-2");
        var exe = JsonSerializer.Serialize(FakeCli.Exe);
        Result? answer = null;
        var runs = await Traced(async () => answer = await new HerrickAI(Settings.Parse($$"""
            {
              "claude": { "model": "test-model", "effort": "low", "cli": [
                { "cliPath": {{exe}}, "model": "other-model" },
                { "cliPath": {{exe}}, "home": {{JsonSerializer.Serialize(second)}} }
              ] }
            }
            """)).QueryAsync("hello"));
        Assert.True(answer is { Text: "ok", Provider: "claude", Route: { Id: "claude-cli-2", Account: 2 } } &&
            answer.Attempts is [{ Id: "claude-cli", Status: "Claude CLI error" }, { Id: "claude-cli-2", Status: "ok" }] &&
            runs.Count(run => (string?)run["claude"] == second) == 1,
            "When the first plan fails, the second answers from its own folder, and each is its own connection");
    }

    [Fact]
    public async Task CopilotCopiesItsSignInFromItsHome()
    {
        var saved = Environment.GetEnvironmentVariable("COPILOT_HOME");
        var tokens = new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }
            .ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var signedOut = Directory.CreateDirectory(Path.Combine(Folder, "copilot")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(Folder, "copilot-2")).FullName;
        await File.WriteAllTextAsync(Path.Combine(second, "config.json"),
            """{ "loggedInUsers": [{ "host": "https://github.com", "login": "second" }] }""");
        try
        {
            foreach (var name in tokens.Keys) Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable("COPILOT_HOME", signedOut);
            var answer = await new HerrickAI(new() { Copilot = new("test-model", "low", Cli: [In(second)]) }).QueryAsync("Say hello.");
            Assert.True(answer.Text == "Hello",
                "Copilot signs in with the account in its home, though your own Copilot isn't signed in");
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_HOME", saved);
            foreach (var (name, value) in tokens) Environment.SetEnvironmentVariable(name, value);
        }
    }
}
