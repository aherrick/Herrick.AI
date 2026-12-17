using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>Allowances: free checks before sending, skipping what is used up until its reset, and paid overage.</summary>
public class QuotaTests : OfflineTest
{
    const string QuotaTest = "HERRICK_AI_QUOTA_TEST";
    const string LimitTest = "HERRICK_AI_LIMIT_TEST";
    const string UsageTrace = "HERRICK_AI_USAGE_TRACE";

    [Fact]
    public async Task ClisReportTokensAndTheirPlanAllowance()
    {
        foreach (var settings in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
        {
            var answer = await new HerrickAI(settings) { FetchQuota = true }.QueryAsync("hello");
            Assert.True(answer.Usage?.TotalTokens == 15 && answer.Limits?[0] is { Unit: LimitUnit.Percent } limit &&
                limit.Remaining == (answer.Provider == "gemini" ? 80 : 75) &&
                limit.Name == (answer.Provider == "gemini" ? "7-day" : "plan"), answer.Provider + " CLI token counts and plan quota");
        }
        var ordered = new HerrickAI(new() { Gemini = Cli(), Grok = Cli(), FoundryLocal = new("local-phi") })
        {
            CanUse = _ => false
        };
        for (int i = 0; i < 3; i++)
        {
            var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => ordered.QueryAsync("order"));
            Assert.True(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-cli", "grok-cli", "foundryLocal"]),
                "Only configured connections are tried in the same order on each call");
        }
    }

    [Fact]
    public async Task CodexReportsItsWindowsWithoutAPrompt()
    {
        try
        {
            var clock = new Clock();
            var client = new HerrickAI(new() { OpenAI = Cli() }) { Clock = clock };
            var first = (await client.GetAvailabilityAsync()).Single();
            var cached = (await client.GetAvailabilityAsync()).Single();
            clock.Time = clock.Time.AddSeconds(1);
            var fresh = (await client.GetAvailabilityAsync(refresh: true)).Single();
            Assert.True(first is { IsAvailable: true, Route.Id: "openai-cli" } && first.Limits is
                [{ Name: "5-hour", Remaining: 75, Unit: LimitUnit.Percent }, { Name: "7-day", Remaining: 99 },
                 { Name: "credits", Remaining: 0, Unit: LimitUnit.Credits }] &&
                first.Limits[0].ResetsAt == DateTimeOffset.FromUnixTimeSeconds(2000000000),
                "Codex app server reports windows, Unix reset times and credits without inference");
            Assert.True(cached.CheckedAt == first.CheckedAt && fresh.CheckedAt == clock.Time,
                "Availability reuses a reading for a minute and refreshes on request");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAvailabilityAsync(ct: new CancellationToken(true)));

            Environment.SetEnvironmentVariable(QuotaTest, "exhausted");
            var separate = new HerrickAI(new() { OpenAI = Cli() });
            Assert.True((await separate.GetAvailabilityAsync()).Single() is
                    { IsAvailable: false, Status: "allowance exhausted", Limits: [{ Remaining: 0 }, ..] } exhausted &&
                exhausted.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000100000) &&
                (await client.GetAvailabilityAsync()).Single().Limits[0].Remaining == 75,
                "A new client reads afresh while the original instance keeps its cached reading");
            Environment.SetEnvironmentVariable(QuotaTest, null);
            Assert.True((await separate.GetAvailabilityAsync(refresh: true)).Single().IsAvailable,
                "A fresh reading replaces the old one, so a refresh can lift exhaustion");
        }
        finally { Environment.SetEnvironmentVariable(QuotaTest, null); }
    }

    [Fact]
    public async Task ExhaustedCodexIsSkippedUntilItsReset()
    {
        try
        {
            Environment.SetEnvironmentVariable(QuotaTest, "exhausted");
            using var http = new HttpClient(new Stub((_, _) => Ok(Good)));
            // Keep the fallback out of this exhaustion-only check.
            var limited = new HerrickAI(new() { OpenAI = Cli(), Grok = Api(), FetchQuota = true }, http)
            {
                CanUse = r => r.Provider == "openai"
            };
            var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => limited.QueryAsync("prompt"));
            var attempt = e.Attempts.Single(a => a.Id == "openai-cli");
            Assert.True(attempt.Skipped && attempt.Status == "allowance exhausted" &&
                attempt.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000100000) &&
                attempt.Limits?.Count == 3, "Exhausted Codex waits for the later reset of both windows");
            var cooled = new List<Attempt>();
            limited.OnAttempt = cooled.Add;
            await Assert.ThrowsAnyAsync<UnavailableException>(() => limited.QueryAsync("another prompt"));
            Assert.True(cooled.Single(a => a.Id == "openai-cli") is { Status: "allowance exhausted", Skipped: true },
                "Known Codex exhaustion is skipped until its reset");

            var started = new List<string>();
            var fallback = new HerrickAI(new()
            {
                OpenAI = Cli(), Grok = Cli(), LogToFile = true, LogDirectory = Path.Combine(Folder, "quota-preflight")
            });
            fallback.OnAttemptStarting = r => started.Add(r.Id);
            var result = await fallback.QueryAsync("prompt");
            Assert.True(fallback.FetchQuota && result.Provider == "grok" &&
                started.SequenceEqual(["grok-cli"]) &&
                result.Attempts[0] is { Id: "openai-cli", Skipped: true, Status: "allowance exhausted" },
                "Quota checks are on by default and exhausted Codex falls back without inference");
            var records = File.ReadLines(fallback.LogPath!).Select(l => JsonNode.Parse(l)!).ToArray();
            Assert.True(records[0]["kind"]?.ToString() == "quota" &&
                records[1]["kind"]?.ToString() == "attempt" &&
                records[1]["details"]?["status"]?.ToString() == "allowance exhausted" &&
                records.Select(r => r["requestId"]?.ToString()).Distinct().Count() == 1 &&
                !records.Any(r => r["kind"]?.ToString() == "start" && r["details"]?["id"]?.ToString() == "openai-cli"),
                "Quota and skip are logged before fallback with the same request ID");

            Environment.SetEnvironmentVariable(QuotaTest, "unavailable");
            var unknown = new HerrickAI(new() { OpenAI = Cli(), Grok = Cli() });
            var unknownStarted = new List<string>();
            unknown.OnAttemptStarting = r => unknownStarted.Add(r.Id);
            var unknownResult = await unknown.QueryAsync("prompt");
            Assert.True(unknownResult.Provider == "grok" && unknownStarted.SequenceEqual(["openai-cli", "grok-cli"]),
                "Unavailable quota allows normal attempts and failure still falls back");

            Environment.SetEnvironmentVariable(QuotaTest, "credits");
            var noCredits = (await new HerrickAI(new() { OpenAI = Cli() }).GetAvailabilityAsync()).Single();
            var creditClient = new HerrickAI(new() { OpenAI = Cli(), AllowPayAsYouGo = true });
            // The fake exec refuses a prompt without an image. Reaching it shows the check allowed the credits.
            var tried = false;
            creditClient.OnAttemptStarting = _ => tried = true;
            await Assert.ThrowsAnyAsync<UnavailableException>(() => creditClient.QueryAsync("prompt"));
            Assert.True(noCredits.Status == "allowance exhausted" && tried,
                "Codex credits after a full window count as pay-as-you-go");
        }
        finally { Environment.SetEnvironmentVariable(QuotaTest, null); }
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("grok")]
    public async Task UsedUpPlansAreCheckedFirstAndRecheckedAfterTheirReset(string name)
    {
        try
        {
            using var http = new HttpClient(new Stub((_, _) =>
                Ok("""{"done":true,"model":"on-device","message":{"content":"fallback"}}""")));
            var trace = Path.Combine(Folder, name + "-usage.txt");
            Environment.SetEnvironmentVariable(UsageTrace, trace);
            Environment.SetEnvironmentVariable(LimitTest, "exhausted");
            var clock = new Clock();
            var settings = name == "gemini"
                ? new Settings { Gemini = Cli(), Ollama = new("on-device") }
                : new Settings { Grok = Cli(), Ollama = new("on-device") };
            var client = new HerrickAI(settings, http) { Clock = clock };
            var started = new List<string>();
            client.OnAttemptStarting = r => started.Add(r.Id);
            var first = await client.QueryAsync("hello");
            var second = await client.QueryAsync("hello again");
            Assert.True(first.Provider == "ollama" && first.Attempts[0].Status == "allowance exhausted" &&
                first.Attempts[0].Skipped && second.Attempts[0] is { Status: "allowance exhausted", Skipped: true } &&
                started.All(id => id == "ollama") && File.ReadAllLines(trace).Length == 1,
                name + " queries quota first and skips inference until the reported reset");
            Environment.SetEnvironmentVariable(LimitTest, null);
            clock.Time = DateTimeOffset.FromUnixTimeSeconds(2000000001);
            var renewed = await client.QueryAsync("renewed");
            var again = await client.QueryAsync("again");
            // One check while exhausted, one after the reset; the answered prompts reuse that reading.
            Assert.True(renewed.Provider == name && again.Provider == name && File.ReadAllLines(trace).Length == 2,
                name + " rechecks after the reset and reuses the reading between calls");

            Environment.SetEnvironmentVariable(LimitTest, "unavailable");
            var unknown = await new HerrickAI(settings, http).QueryAsync("hello");
            Assert.True(unknown.Provider == name, name + " attempts normally when the quota query fails");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LimitTest, null);
            Environment.SetEnvironmentVariable(UsageTrace, null);
        }
    }

    [Fact]
    public async Task GrokOverageIsPayAsYouGo()
    {
        try
        {
            Environment.SetEnvironmentVariable(LimitTest, "overage");
            var blocked = (await new HerrickAI(new() { Grok = Cli() }).GetAvailabilityAsync()).Single();
            var overage = await new HerrickAI(new() { Grok = Cli(), AllowPayAsYouGo = true }).QueryAsync("hello");
            Assert.True(blocked.Status == "allowance exhausted" && overage.Provider == "grok",
                "Grok's paid overage runs only with allowPayAsYouGo");
        }
        finally { Environment.SetEnvironmentVariable(LimitTest, null); }
    }

    [Fact]
    public async Task AReserveKeepsPartOfAPlanForYou()
    {
        // Codex has 75% of its 5-hour window and 99% of its week left.
        static Settings Codex(int reserve) => new() { OpenAI = new("test-model", "low", Cli: [new(FakeCli.Exe, ReservePercent: reserve)]) };
        var reserved = (await new HerrickAI(Codex(80)).GetAvailabilityAsync()).Single();
        var open = (await new HerrickAI(Codex(70)).GetAvailabilityAsync()).Single();
        Assert.True(reserved is { IsAvailable: false, Status: "reserve reached" } &&
            reserved.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000000000) && open.IsAvailable,
            "A plan window down to its reserve closes the CLI until that window resets, and one above it stays open");

        // Claude Code reports 75% of its 5-hour window left with each answer.
        var claude = new HerrickAI(new() { Claude = Cli(), ReservePercent = 80 });
        var first = await claude.QueryAsync("hello");
        var second = await Assert.ThrowsAsync<UnavailableException>(() => claude.QueryAsync("hello again"));
        Assert.True(first.Provider == "claude" &&
            second.Attempts is [{ Id: "claude-cli", Status: "reserve reached", Skipped: true }] &&
            second.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000000000),
            "The file's reserve applies to each CLI, which stops once an answer reports it reached");
    }

    [Fact]
    public async Task ApiRateLimitHeadersAreUsedBeforeSending()
    {
        var clock = new Clock();
        var stub = new Stub((request, _) =>
        {
            var response = Ok(Good);
            if (request.RequestUri!.Host == "api.openai.com")
            {
                response.Headers.Add("x-ratelimit-remaining-tokens", "0");
                response.Headers.Add("x-ratelimit-reset-tokens", "1m20s");
            }
            return response;
        });
        using var http = new HttpClient(stub);
        var api = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http) { Clock = clock };
        await api.QueryAsync("first");
        var limited = await api.QueryAsync("second");
        Assert.True(limited.Provider == "grok" && limited.Attempts[0] is { Skipped: true, Status: "allowance exhausted" } &&
            limited.Attempts[0].RetryAt == clock.Time.AddSeconds(80) && stub.Calls == 2,
            "API preflight uses known response headers without another inference call");
        clock.Time = clock.Time.AddSeconds(81);
        Assert.True((await api.QueryAsync("third")).Provider == "openai" && stub.Calls == 3,
            "API route is retried after its response-header reset delay");
    }
}
