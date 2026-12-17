namespace Herrick.AI.Tests;

/// <summary>
/// The Copilot CLI: a home of its own with only the sign-in, an answer that streams, and the monthly allowance read
/// for free.
/// </summary>
public class CopilotTests : OfflineTest
{
    const string Home = "COPILOT_HOME";
    const string Scenario = "HERRICK_AI_COPILOT_TEST";
    static readonly string[] Tokens = ["COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"];

    // Runs a test with Copilot's own home set to a folder of the test's, signed in or not, and no token variables.
    async Task Signed(bool signedIn, Func<Task> test)
    {
        var saved = Tokens.Append(Home).ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var mine = Directory.CreateDirectory(Path.Combine(Folder, "copilot")).FullName;
        if (signedIn)
            await File.WriteAllTextAsync(Path.Combine(mine, "config.json"), """
                // Copilot's own state
                { "loggedInUsers": [{ "host": "https://github.com", "login": "someone" }] }
                """);
        try
        {
            foreach (var name in Tokens) Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(Home, mine);
            await test();
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public async Task CopilotStreamsFromAHomeOfItsOwn() => await Signed(true, async () =>
    {
        var ai = new HerrickAI(new() { Copilot = Cli() });
        var answer = ai.StreamAsync("Say hello.");
        var pieces = new List<string>();
        await foreach (var piece in answer) pieces.Add(piece);
        Assert.True(pieces is ["Hel", "lo"] && answer.Result.Text == "Hello" && answer.Result.Route.Id == "copilot-cli" &&
            answer.Result.Usage is { InputTokens: 12, OutputTokens: 3, CachedInputTokens: 1, ThinkingTokens: 2 },
            "Copilot's answer streams without its thinking, from a home holding only the sign-in, with no tools");
        var whole = await ai.QueryAsync("Say hello again.");
        Assert.True(whole.Text == "Hello", "The same answer comes whole to QueryAsync");

        var limits = (await ai.GetAvailabilityAsync(refresh: true))[0].Limits;
        Assert.True(limits is [{ Name: "1-month", Remaining: 42.7, Unit: LimitUnit.Percent }] &&
            limits[0].ResetsAt == new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "The monthly allowance is read for free, and unlimited chat is left out");
    });

    [Fact]
    public async Task AnExhaustedPlanAnswersOnlyAsPayAsYouGo() => await Signed(true, async () =>
    {
        try
        {
            Environment.SetEnvironmentVariable(Scenario, "exhausted");
            var plan = await Assert.ThrowsAsync<UnavailableException>(() =>
                new HerrickAI(new() { Copilot = Cli() }).QueryAsync("Say hello."));
            var overage = await new HerrickAI(new() { Copilot = new("test-model", "low", Cli: [new(FakeCli.Exe,
                AllowPayAsYouGo: true)]) }).QueryAsync("Say hello.");
            Assert.True(plan.Attempts is [{ Status: "allowance exhausted", Skipped: true }] &&
                overage.Attempts is [{ Status: "ok", PayAsYouGo: true }],
                "A used-up plan waits, unless its paid overage is allowed, which bills");
        }
        finally { Environment.SetEnvironmentVariable(Scenario, null); }
    });

    [Fact]
    public async Task CopilotNeedsASignIn() => await Signed(false, async () =>
    {
        var failed = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickAI(new() { Copilot = Cli(), FetchQuota = false }).QueryAsync("Say hello."));
        Assert.True(failed.Attempts is [{ Status: "Copilot login required" }], "Without a sign-in, Copilot isn't started");
    });
}
