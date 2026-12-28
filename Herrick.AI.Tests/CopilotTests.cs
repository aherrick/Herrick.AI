namespace Herrick.AI.Tests;

/// <summary>
/// The Copilot CLI: a home of its own with only the sign-in, an answer that streams, and the monthly allowance read
/// for free.
/// </summary>
public class CopilotTests : OfflineTest
{
    // Copilot's own home and the GitHub CLI's are folders of the test's, signed out, and no variable signs it in.
    public CopilotTests()
    {
        foreach (var name in new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" })
        {
            SetVariable(name, null);
        }
        SetVariable("COPILOT_HOME", Path.Combine(Folder, "copilot"));
        SetVariable("GH_CONFIG_DIR", Path.Combine(Folder, "gh"));
    }

    // Signs in to Copilot in its own home, or in another, and returns that home.
    string SignIn(string home = "copilot")
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, home)).FullName;
        File.WriteAllText(Path.Combine(folder, "config.json"), """
            // Copilot's own state
            { "loggedInUsers": [{ "host": "https://github.com", "login": "someone" }] }
            """);
        return folder;
    }

    [Fact]
    public async Task CopilotStreamsFromAHomeOfItsOwn()
    {
        SignIn();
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
        Assert.True(limits is [{ Name: "1-month", Remaining: 42.7, Unit: LimitUnit.Percent, UsedUsd: 229.2m, BudgetUsd: 400 }] &&
            limits[0].ResetsAt == new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "The monthly allowance is read for free, in dollars too, and unlimited chat is left out");
    }

    [Fact]
    public async Task AnExhaustedPlanAnswersOnlyAsPayAsYouGo()
    {
        SignIn();
        SetVariable("HERRICK_AI_COPILOT_TEST", "exhausted");
        var plan = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickAI(new() { Copilot = Cli() }).QueryAsync("Say hello."));
        var overage = await new HerrickAI(new() { Copilot = new("test-model", "low", Cli: [new(FakeCli.Exe,
            AllowPayAsYouGo: true)]) }).QueryAsync("Say hello.");
        Assert.True(plan.Attempts is [{ Status: "allowance exhausted", Skipped: true,
                Limits: [{ UsedUsd: 402.5m, BudgetUsd: 400 }] }] &&
            overage.Attempts is [{ Status: "ok", PayAsYouGo: true }],
            "A used-up plan waits, unless its paid overage is allowed, which bills and counts as used");
    }

    [Fact]
    public async Task CopilotCopiesItsSignInFromItsHome()
    {
        var second = new CliSettings(FakeCli.Exe, Home: SignIn("copilot-2"));
        var answer = await new HerrickAI(new() { Copilot = new("test-model", "low", Cli: [second]) }).QueryAsync("Say hello.");
        Assert.True(answer.Text == "Hello",
            "Copilot signs in with the account in its home, though your own Copilot isn't signed in");
    }

    [Fact]
    public async Task CopilotUsesTheGitHubCliSignIn()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "gh")).FullName;
        File.WriteAllText(Path.Combine(folder, "hosts.yml"), "github.com:\n    user: someone\n");
        var answer = await new HerrickAI(new() { Copilot = Cli() }).QueryAsync("Say hello.");
        Assert.True(answer.Text == "Hello", "Copilot without a sign-in of its own uses the GitHub CLI's");

        var second = new CliSettings(FakeCli.Exe, Home: Path.Combine(Folder, "copilot-2"));
        var failed = await Assert.ThrowsAsync<UnavailableException>(() => new HerrickAI(new()
            { Copilot = new("test-model", "low", Cli: [second]), FetchQuota = false }).QueryAsync("Say hello."));
        Assert.True(failed.Attempts is [{ Status: "Copilot login required" }],
            "Another account's home isn't signed in with the GitHub CLI's account");
    }

    [Fact]
    public async Task VsCodeReadsTheAllowanceWithoutTheCli()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "VS Code is looked for only on Windows.");
        SignIn();
        var vsCode = Path.Combine(Folder, "VS Code");
        string bin = Path.Combine(vsCode, "bin"), shim = Path.Combine(bin, FakeCli.Shim);
        FakeCli.CopyTo(shim, "copilot.exe");
        File.WriteAllText(Path.Combine(bin, "code.cmd"), "");
        SetVariable("PATH", string.Join(Path.PathSeparator, shim, bin, Environment.GetEnvironmentVariable("PATH")));
        var ai = new HerrickAI(new() { Copilot = new("test-model", Cli: [new()]) });
        var before = (await ai.GetAvailabilityAsync(refresh: true))[0].Limits;

        FakeCli.CopyTo(Path.Combine(vsCode, "1a2b3c4d5e", "resources", "app", "node_modules.asar.unpacked", "@microsoft",
            "copilot-sdk-win32-x64", "prebuilds", "win32-x64"), "copilot-runtime.exe");
        var after = (await ai.GetAvailabilityAsync(refresh: true))[0].Limits;
        Assert.True(before is [] && after is [{ Name: "1-month", Remaining: 42.7 }],
            "When VS Code's copilot has no CLI to start, the runtime of VS Code's own Copilot reads the allowance");
    }

    [Fact]
    public async Task CopilotNeedsASignIn()
    {
        var failed = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickAI(new() { Copilot = Cli(), FetchQuota = false }).QueryAsync("Say hello."));
        Assert.True(failed.Attempts is [{ Status: "Copilot login required" }], "Without a sign-in, Copilot isn't started");
    }
}
