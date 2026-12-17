using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>
/// Prices fill in the costs a provider leaves out, and a monthly budget lets a pay-as-you-go connection spend until
/// it is used up.
/// </summary>
public class BudgetTests : OfflineTest
{
    /// <summary>An API connection with a monthly budget, and the price it needs to count what it spends.</summary>
    static ProviderSettings Budgeted(decimal budget) => new("test-model", "low",
        Api: [new(Var(Key), AllowPayAsYouGo: true, MonthlyBudget: budget)], Price: new(Input: 2, Output: 10));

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
        var api = await new HerrickAI(new() { OpenAI = Api() with { Price = price } }, http).QueryAsync("hello");
        Assert.True(api.Usage is { CostUsd: Cost, ApiEquivalentUsd: null }, "What a pay-as-you-go answer cost");
        // The same at gpt-6.1-sol's list price, which is built in: $2, $0.10 cached and $10.
        var known = await new HerrickAI(new() { OpenAI = new("gpt-6.1-sol", "low", Api: [new(Var(Key), AllowPayAsYouGo: true)]) }, http)
            .QueryAsync("hello");
        Assert.True(known.Usage is { CostUsd: 0.00324m }, "A well-known model's list price needs no settings");
        // Grok's CLI reports 10 tokens in, and 5 out with 2 more spent thinking: 10 × $2 + 7 × $10, per million tokens.
        var plan = await new HerrickAI(new() { Grok = Cli() with { Price = price } }).QueryAsync("hello");
        Assert.True(plan.Usage is { ApiEquivalentUsd: 0.00009m, CostUsd: null }, "What a plan's answer would have cost");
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
    public async Task WithMoneyLeftABudgetedConnectionAnswers()
    {
        using var http = new HttpClient(new Stub((_, _) => Ok(Good)));
        var asked = new List<string>();
        var client = new HerrickAI(new() { OpenAI = Budgeted(5) }, http)
        {
            SpentThisMonth = route => { asked.Add(route.Id); return 4.99m; }
        };
        var result = await client.QueryAsync("hello");
        Assert.True(result.Provider == "openai" && result.Attempts is [{ Status: "ok", PayAsYouGo: true }] &&
            asked.Contains("openai-api"), "A budget with money left lets a pay-as-you-go connection answer");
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
    public async Task ASpentBudgetWaitsForTheDayItStartsOver()
    {
        var never = Never();
        using var http = new HttpClient(never);
        // 3 PM on December 16th, and the budget month starts on the 14th, the day a monthly credit arrives.
        var behind = TimeSpan.FromHours(-5);
        var clock = new Clock
        {
            Zone = TimeZoneInfo.CreateCustomTimeZone("Test", behind, "Test", "Test"),
            Time = new DateTimeOffset(2026, 12, 16, 15, 0, 0, behind)
        };
        var budgeted = Budgeted(5);
        var settings = new Settings { OpenAI = budgeted with { Api = [budgeted.Api![0] with { BudgetResetsOn = 14 }] } };
        var client = new HerrickAI(settings, http) { Clock = clock, SpentThisMonth = _ => 5 };
        var renews = new DateTimeOffset(2027, 1, 14, 0, 0, 0, behind);
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => client.QueryAsync("hello"));
        var availability = (await client.GetAvailabilityAsync()).Single();
        Assert.True(e.Attempts is [{ Status: "monthly budget reached", Skipped: true }] && e.RetryAt == renews &&
            availability is { Status: "monthly budget reached", SpentThisMonth: 5, Route.BudgetResetsOn: 14 } &&
            availability.RetryAt == renews && availability.BudgetResetsAt == renews &&
            availability.Route.BudgetMonthStart(clock) == new DateTimeOffset(2026, 12, 14, 0, 0, 0, behind) &&
            never.Calls == 0, "A spent budget waits for local midnight on its own day of next month");
    }

    [Theory]
    // Before its day, the budget month began on last month's.
    [InlineData(14, "2026-12-13T23:59", "2026-11-14", "2026-12-14")]
    // At midnight on its day, a new one begins.
    [InlineData(14, "2026-12-14T00:00", "2026-12-14", "2027-01-14")]
    [InlineData(1, "2026-12-31T23:59", "2026-12-01", "2027-01-01")]
    // A month too short for the day starts it on its last day.
    [InlineData(31, "2027-02-15T12:00", "2027-01-31", "2027-02-28")]
    [InlineData(31, "2027-02-28T00:00", "2027-02-28", "2027-03-31")]
    [InlineData(30, "2028-02-29T09:00", "2028-02-29", "2028-03-30")]
    public async Task ABudgetMonthRunsFromItsDayToTheSameDayNextMonth(int day, string now, string start, string end)
    {
        var behind = TimeSpan.FromHours(-5);
        DateTimeOffset At(string local) => new(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture), behind);
        var clock = new Clock { Zone = TimeZoneInfo.CreateCustomTimeZone("Test", behind, "Test", "Test"), Time = At(now) };
        var budgeted = Budgeted(5);
        var settings = new Settings { OpenAI = budgeted with { Api = [budgeted.Api![0] with { BudgetResetsOn = day }] } };
        var availability = (await new HerrickAI(settings, new HttpClient(Never())) { Clock = clock, SpentThisMonth = _ => 0 }
            .GetAvailabilityAsync()).Single();
        Assert.True(availability.Route.BudgetMonthStart(clock) == At(start) && availability.BudgetResetsAt == At(end),
            $"From {day} at {now}: {availability.Route.BudgetMonthStart(clock)} to {availability.BudgetResetsAt}");
    }

    [Fact]
    public async Task PlansGoBeforeABudget()
    {
        using var http = new HttpClient(Never());
        var result = await new HerrickAI(new() { OpenAI = Budgeted(5), Grok = Cli() }, http) { SpentThisMonth = _ => 0 }
            .QueryAsync("hello");
        Assert.True(result.Provider == "grok" && result.Attempts is [{ Id: "grok-cli", Status: "ok" }],
            "A plan goes before a budget, wherever it is written");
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
