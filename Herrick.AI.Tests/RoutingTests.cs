using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>Which connection answers: the order written, plans before billing, cooldowns, skips and fallback.</summary>
public class RoutingTests : OfflineTest
{
    [Fact]
    public async Task ApisAreTriedInOrderAndWaitForRetryAfter()
    {
        var clock = new Clock();
        var openai = 0;
        var stub = new Stub((req, body) =>
        {
            if (req.Headers.Authorization?.ToString() != "Bearer offline" ||
                req.RequestUri!.AbsolutePath != "/v1/responses" ||
                (string?)JsonNode.Parse(body)?["reasoning"]?["effort"] != "low")
                throw new Exception("Invalid Responses request");
            if (req.RequestUri.Host == "api.openai.com" && ++openai == 1)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                limited.Headers.Add("x-ratelimit-remaining-requests", "0");
                return limited;
            }
            return Ok(Good);
        });
        using var http = new HttpClient(stub);
        var log = new List<Attempt>();
        var ai = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http) { Clock = clock, OnAttempt = log.Add };
        var a = await ai.QueryAsync("one");
        Assert.True(a.Provider == "grok" && a.Model == "reported" && a.Text == "hello" && stub.Calls == 2,
            "Configured API order, next connection on 429, first success wins");
        Assert.True(log.Count == 2 && log[0].Limits?[0] is { Name: "requests", Remaining: 0, Unit: LimitUnit.Requests } &&
            a.Usage?.InputTokens == 10 && a.Limits == null, "Logs, token counts and unknown limits");
        Assert.True((await ai.QueryAsync("two")).Attempts[0] is { Status: "HTTP 429", Skipped: true } && openai == 1,
            "Skip until Retry-After");
        clock.Time = clock.Time.AddSeconds(31);
        Assert.True((await ai.QueryAsync("three")).Provider == "openai" && openai == 2, "Restored priority after reset");
        ai.OnAttempt = _ => throw new IOException();
        Assert.True((await ai.QueryAsync("four")).Provider == "openai" && openai == 3,
            "Logger failure cannot trigger another call");
    }

    [Fact]
    public async Task NothingIsSentWhenNoConnectionMayRun()
    {
        var never = new Stub((_, _) => throw new Exception("Unexpected request"));
        using var http = new HttpClient(never);
        var filtered = new HerrickAI(new() { OpenAI = Api(metered: true), Claude = Api(metered: true), Grok = Api() }, http)
        {
            CanUse = _ => false
        };
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => filtered.QueryAsync("x"));
        Assert.True(e.Attempts.Count == 3, "Billing gate, preflight and aggregate failure");
        var snapshot = await new HerrickAI(new()
        {
            OpenAI = Api(metered: true), Grok = new("m", Api: new("HERRICK_AI_UNSET_KEY", Metered: false)),
            Ollama = new("local-model", Local: new())
        }, http).GetAvailabilityAsync(refresh: true);
        Assert.True(snapshot.Select(a => $"{a.Route.Id}:{a.Status}").SequenceEqual(
                ["openai-api:billing disabled", "grok-api:key unavailable", "ollama-local:available"]),
            "Availability lists every connection in order without sending a prompt");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HerrickAI(new() { Grok = Api() }, http).QueryAsync("x", new CancellationToken(true)));
        Assert.True(never.Calls == 0, "Caller cancellation stops all routes");
    }

    [Fact]
    public async Task ApiLimitsFallBackToALocalCli()
    {
        var path = Path.Combine(Folder, "ai.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { openai = Api(), gemini = Cli() }));
        var stub = new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        using var http = new HttpClient(stub);
        var client = new HerrickAI(Settings.Load(path), http);
        var first = await client.QueryAsync("hello");
        var second = await client.QueryAsync("hello again");
        Assert.True(first.Text == "ok" && first.Attempts is
            [{ Id: "openai-api", Status: "HTTP 429" }, { Id: "gemini-local", Status: "ok" }] &&
            second.Attempts[0] is { Status: "HTTP 429", Skipped: true } && second.Provider == "gemini" && stub.Calls == 1,
            "One config and client handle API limits, local fallback and cooldown");
    }

    [Fact]
    public async Task ImagesFailOverBetweenApis()
    {
        var image = Path.Combine(Folder, "photo 1.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var probe = new Stub((req, content) =>
        {
            var json = JsonNode.Parse(content)!;
            if (!content.Contains("AQID") || !content.Contains("color")) throw new Exception("Missing image or prompt");
            switch (req.RequestUri!.Host)
            {
                case "api.anthropic.com":
                    Assert.True(req.Headers.Contains("x-api-key") && (string?)json["output_config"]?["effort"] == "low",
                        "Claude API request");
                    return new(HttpStatusCode.ServiceUnavailable);
                case "generativelanguage.googleapis.com":
                    Assert.True(req.Headers.Contains("x-goog-api-key") &&
                        (string?)json["generationConfig"]?["thinkingConfig"]?["thinkingLevel"] == "LOW", "Gemini API request");
                    return new(HttpStatusCode.ServiceUnavailable);
                case "stub.invalid":
                    Assert.True(req.Headers.Contains("api-key") && (string?)json["reasoning_effort"] == "low",
                        "Foundry API request");
                    return Ok("""{"choices":[{"finish_reason":"stop","message":{"content":"{\"color\":\"red\"}"}}],"usage":{"prompt_tokens":12,"completion_tokens":4}}""");
                default: throw new Exception("Wrong endpoint");
            }
        });
        using var http = new HttpClient(probe);
        var vision = new HerrickAI(new() { Claude = Api(), Gemini = Api(), AzureFoundry = Api(endpoint: Url) }, http);
        var house = await vision.QueryAsync("color?", [image]);
        Assert.True(house.Text == "{\"color\":\"red\"}" && house.Provider == "azureFoundry" &&
            house.Attempts[0].Status == "HTTP 503" && house.Attempts[1].Status == "HTTP 503",
            "Multimodal requests fail over to the next configured provider");
        Assert.True(house.Usage is { InputTokens: 12, OutputTokens: 4 }, "Winning provider reports tokens");
    }

    [Fact]
    public async Task EachCliAnswersFromAFreshRun()
    {
        var image = Path.Combine(Folder, "photo 1.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var codex = await new HerrickAI(new() { OpenAI = Cli() }).QueryAsync("color?", [image]);
        Assert.True(codex.Text.Contains("blue") && codex.Usage?.OutputTokens == 2,
            "Fresh Codex CLI invocation handles images and reports tokens");
        var claude = await new HerrickAI(new() { Claude = Cli() }).QueryAsync("hello");
        Assert.True(claude.Text == "ok" && claude.Usage?.OutputTokens == 5 &&
            claude.Limits?[0] is { Name: "five hour", Remaining: 75, Unit: LimitUnit.Percent },
            "ClaudeCode.Cli simulated plan window and usage");
        var typedClaude = await new HerrickAI(new() { Claude = Cli() }).QueryAsync<House>("Describe a blue house.");
        Assert.True(typedClaude.Data.Color == "blue", "Claude Code receives the generated typed schema");
        foreach (var settings in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
        {
            var item = await new HerrickAI(settings).QueryAsync("hello");
            Assert.True(item.Text == "ok", item.Provider + " simulated text CLI");
        }
    }

    [Fact]
    public async Task EachPromptStandsAlone()
    {
        var bodies = new List<JsonNode>();
        var stub = new Stub((_, body) =>
        {
            bodies.Add(JsonNode.Parse(body)!);
            return bodies.Count == 2 ? new(HttpStatusCode.TooManyRequests) : Ok(Good);
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http);
        var first = await client.QueryAsync("My name is Andrew.");
        var second = await client.QueryAsync("What is my name?");
        Assert.True(first.Attempts[^1].RequestId != second.Attempts[^1].RequestId &&
            first.Provider == "openai" && second.Provider == "grok",
            "Reusing one client sends independent requests and retains fallback state");
        Assert.True(bodies.Count == 3 && bodies.Skip(1).All(b =>
            b["previous_response_id"] == null && b["conversation"] == null &&
            (bool?)b["store"] == false && b["input"] is JsonArray { Count: 1 } &&
            b["input"]![0]!["content"]![0]!["text"]!.ToString() == "What is my name?"),
            "Only the current prompt reaches the first provider and its fallback");
        Assert.True(typeof(HerrickAI).GetMethods().Where(m => m.Name == "QueryAsync")
            .All(m => m.GetParameters()[0].ParameterType == typeof(string) || m.GetParameters()[0].ParameterType == typeof(Prompt)),
            "Public requests take one prompt, as a string or a Prompt, and never a conversation");
    }

    [Fact]
    public async Task PlansGoBeforeAnythingThatBills()
    {
        var ordered = new HerrickAI(new() { OpenAI = Api(metered: true), Gemini = Cli(), AllowMetered = true })
        {
            CanUse = _ => false
        };
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => ordered.QueryAsync("order"));
        Assert.True(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-local", "openai-api"]),
            "A plan written after a metered API is still tried first");

        const string Limit = "HERRICK_AI_LIMIT_TEST";
        try
        {
            // Grok is used up but pays for overage; Claude Code still has its plan.
            Environment.SetEnvironmentVariable(Limit, "overage");
            var planFirst = await new HerrickAI(new() { Grok = Cli(), Claude = Cli(), AllowMetered = true }).QueryAsync("hello");
            Assert.True(planFirst.Provider == "claude" && planFirst.Attempts is [{ Id: "claude-local", Metered: false }],
                "A plan with allowance goes before another plan's paid overage");
            var overage = await new HerrickAI(new() { Grok = Cli(), Gemini = Cli(), AllowMetered = true }).QueryAsync("hello");
            Assert.True(overage.Provider == "grok" && overage.Attempts is
                [{ Id: "gemini-local", Status: "allowance exhausted", Skipped: true }, { Id: "grok-local", Status: "ok", Metered: true }],
                "Paid overage is tried after the plans, and its attempt is marked metered");
        }
        finally { Environment.SetEnvironmentVariable(Limit, null); }
    }
}
