using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>
/// Prices fill in the costs a provider leaves out, and a monthly budget lets a metered connection run without
/// allowMetered until it is spent.
/// </summary>
public class BudgetTests : OfflineTest
{
    /// <summary>A metered API connection with a monthly budget, and the price it needs to count what it spends.</summary>
    static ProviderSettings Budgeted(decimal budget) =>
        new("test-model", "low", Api: new(Key, MonthlyBudget: budget), Price: new(Input: 2, Output: 10));

    static Stub Never() => new((_, _) => throw new Exception("Unexpected request"));

    [Fact]
    public async Task APriceFillsInTheCostAProviderLeavesOut()
    {
        // 1,000 tokens in, 400 of them cached, and 200 out.
        var answer = JsonNode.Parse(Good)!;
        answer["usage"] = JsonNode.Parse("""{"input_tokens":1000,"input_tokens_details":{"cached_tokens":400},"output_tokens":200}""");
        using var http = new HttpClient(new Stub((_, _) => Ok(answer.ToJsonString())));
        var price = new Price(Input: 2, Output: 10, CachedInput: 0.5m);
        // 600 × $2 + 400 × $0.50 + 200 × $10, per million tokens.
        const decimal Cost = 0.0034m;
        var plan = await new HerrickAI(new() { OpenAI = Api() with { Price = price } }, http).QueryAsync("hello");
        var metered = await new HerrickAI(new() { OpenAI = Api(metered: true) with { Price = price }, AllowMetered = true }, http)
            .QueryAsync("hello");
        Assert.True(plan.Usage is { ApiEquivalentUsd: Cost, CostUsd: null }, "What a plan's answer would have cost");
        Assert.True(metered.Usage is { CostUsd: Cost, ApiEquivalentUsd: null }, "What a metered answer cost");
    }

    [Fact]
    public async Task ABudgetIsSkippedUntilTheClientKnowsWhatWasSpent()
    {
        var never = Never();
        using var http = new HttpClient(never);
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() =>
            new HerrickAI(new() { OpenAI = Budgeted(5) }, http).QueryAsync("hello"));
        Assert.True(e.Attempts is [{ Id: "openai-api", Status: "budget not tracked", Skipped: true }] && never.Calls == 0,
            "Without SpentThisMonth a budget can't be kept, so nothing is sent");
    }

    [Fact]
    public async Task WithMoneyLeftAMeteredConnectionRunsWithoutAllowMetered()
    {
        using var http = new HttpClient(new Stub((_, _) => Ok(Good)));
        var asked = new List<string>();
        var client = new HerrickAI(new() { OpenAI = Budgeted(5) }, http)
        {
            SpentThisMonth = route => { asked.Add(route.Id); return 4.99m; }
        };
        var result = await client.QueryAsync("hello");
        Assert.True(result.Provider == "openai" && result.Attempts is [{ Status: "ok", Metered: true }] &&
            asked.Contains("openai-api"), "A budget with money left lets a metered connection answer");
    }

    [Fact]
    public async Task ASpentBudgetWaitsForTheFirstOfNextMonth()
    {
        var never = Never();
        using var http = new HttpClient(never);
        // 11 PM on New Year's Eve, five hours behind UTC, where it is already January.
        var behind = TimeSpan.FromHours(-5);
        var clock = new Clock
        {
            Zone = TimeZoneInfo.CreateCustomTimeZone("Test", behind, "Test", "Test"),
            Time = new DateTimeOffset(2026, 12, 31, 23, 0, 0, behind)
        };
        var client = new HerrickAI(new() { OpenAI = Budgeted(5) }, http) { Clock = clock, SpentThisMonth = _ => 5 };
        var renews = new DateTimeOffset(2027, 1, 1, 0, 0, 0, behind);
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => client.QueryAsync("hello"));
        Assert.True(e.Attempts is [{ Status: "monthly budget reached", Skipped: true }] &&
            e.Attempts[0].RetryAt == renews && e.RetryAt == renews && never.Calls == 0,
            "A spent budget waits for local midnight on the first of next month");
        var availability = (await client.GetAvailabilityAsync()).Single();
        Assert.True(availability is { IsAvailable: false, Status: "monthly budget reached" } && availability.RetryAt == renews,
            "Availability shows the spent budget and when it renews");
    }

    [Fact]
    public async Task PlansGoBeforeABudget()
    {
        using var http = new HttpClient(new Stub((req, _) =>
            req.RequestUri!.Host == "api.x.ai" ? Ok(Good) : throw new Exception("The budget went first")));
        var result = await new HerrickAI(new() { OpenAI = Budgeted(5), Grok = Api() }, http) { SpentThisMonth = _ => 0 }
            .QueryAsync("hello");
        Assert.True(result.Provider == "grok" && result.Attempts is [{ Id: "grok-api", Status: "ok" }],
            "A connection that doesn't bill goes before a budget, wherever it is written");
    }

    [Fact]
    public async Task ABudgetRunsABatchOnePromptAtATime()
    {
        var stub = new Stub((req, _) =>
            req.RequestUri!.AbsolutePath == "/v1/responses" ? Ok(Good) : throw new Exception("A budget paid for a native batch"));
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { OpenAI = Budgeted(5) }, http) { SpentThisMonth = _ => 0 };
        var job = await client.SubmitBatchAsync([new BatchRequest("a", "one"), new BatchRequest("b", "two")]);
        Assert.True(job.IsIndividual && (await client.GetBatchResultsAsync(job)).All(r => r.Response?.Text == "hello") &&
            stub.Calls == 2, "A batch's cost is known only later, so a budget runs its prompts one at a time instead");
    }
}
