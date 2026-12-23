using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>
/// More than one plan of a provider: each cli in a list is its own connection, and each CLI signs in from its home.
/// </summary>
public class AccountTests : OfflineTest
{
    // Where the fake CLIs write down each run: its arguments and the sign-in folders it was given.
    string Homes => Path.Combine(Folder, "homes.txt");

    public AccountTests() => SetVariable(FakeCli.HomeTrace, Homes);

    JsonNode[] Runs() => [.. File.ReadAllLines(Homes).Select(line => JsonNode.Parse(line)!)];

    static CliSettings In(string home) => new(FakeCli.Exe, Home: home);

    [Fact]
    public async Task EachCliSignsInFromItsHome()
    {
        var image = Photo("house.png");
        var (claude, codex, grok) = (Path.Combine(Folder, "claude-2"), Path.Combine(Folder, "codex-2"),
            Path.Combine(Folder, "grok-2"));
        await new HerrickAI(new() { Claude = new("test-model", "low", Cli: [In(claude)]) }).QueryAsync("hello");
        var openai = new HerrickAI(new() { OpenAI = new("test-model", "low", Cli: [In(codex)]) });
        await openai.QueryAsync("color?", [image]);
        await openai.GetAvailabilityAsync(refresh: true);
        var xai = new HerrickAI(new() { Grok = new("test-model", "low", Cli: [In(grok)]) });
        await xai.QueryAsync("hello");
        await xai.GetAvailabilityAsync(refresh: true);
        var runs = Runs();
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
        var second = Path.Combine(Folder, "claude-accounts", "backup");
        var exe = JsonSerializer.Serialize(FakeCli.Exe);
        var answer = await new HerrickAI(Settings.Parse($$"""
            {
              "claude": { "model": "test-model", "effort": "low", "cli": [
                { "cliPath": {{exe}}, "model": "other-model" },
                { "cliPath": {{exe}}, "home": {{JsonSerializer.Serialize(second)}} }
              ] }
            }
            """)).QueryAsync("hello");
        Assert.True(answer is { Text: "ok", Provider: "claude", Route.Id: "claude-cli-backup" } &&
            answer.Attempts is [{ Id: "claude-cli", Status: "Claude CLI error" }, { Id: "claude-cli-backup", Status: "ok" }] &&
            Runs().Count(run => (string?)run["claude"] == second) == 1,
            "When the first plan fails, the second answers from its own folder, and goes by that folder's name");
    }

    [Fact]
    public async Task AnAccountIsTheSameConnectionWhereverItsListed()
    {
        var backup = In(Path.Combine(Folder, "claude-accounts", "backup"));
        var desktop = new HerrickAI(new() { Claude = new("test-model", "low", Cli: [new(FakeCli.Exe), backup]) });
        var app = desktop.With(new() { Claude = new("test-model", "low", Cli: [backup]) });
        await app.QueryAsync("hello");
        Assert.True(await desktop.GetAvailabilityAsync() is
                [{ Route.Id: "claude-cli", Limits: [] }, { Route.Id: "claude-cli-backup", Limits: [_, ..] }],
            "What one app's answer says is left of an account is known to a client that lists it second");
    }
}
