using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>Which connection answers: the order written, plans before pay-as-you-go, cooldowns, skips and fallback.</summary>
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
    public async Task ClientsMadeWithAnotherShareWhatItLearned()
    {
        var clock = new Clock();
        var openai = 0;
        var stub = new Stub((req, _) =>
        {
            if (req.RequestUri!.Host != "api.openai.com") return Ok(Good);
            ++openai;
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return limited;
        });
        using var http = new HttpClient(stub);
        var log = new List<Attempt>();
        var desktop = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http) { Clock = clock, OnAttempt = log.Add };
        await desktop.QueryAsync("one");

        // An app's own settings, as its ai.json would have them, with the same connections set up the same way.
        var app = desktop.With(Settings.Parse($$"""
            // This app's connections
            {
              "openai": { "model": "test-model", "effort": "low", "api": { "key": "{{Var(Key)}}", "allowPayAsYouGo": true } },
              "grok": { "model": "test-model", "effort": "low", "api": { "key": "{{Var(Key)}}", "allowPayAsYouGo": true } },
            }
            """));
        var shared = await app.QueryAsync("two");
        Assert.True(shared.Provider == "grok" && shared.Attempts[0] is { Id: "openai-api", Status: "HTTP 429", Skipped: true } &&
            openai == 1, "A client made With another skips the connection it found rate limited, without sending to it");

        var other = desktop.With(new() { OpenAI = new("other-model", "low", Api: [new(Var(Key), AllowPayAsYouGo: true)]), Grok = Api() });
        var apart = await other.QueryAsync("three");
        Assert.True(apart.Provider == "grok" && apart.Attempts[0] is { Id: "openai-api", Skipped: false } && openai == 2 &&
            log.Count == 6, "A connection set up another way learns for itself, and the callbacks come along");
    }

    [Fact]
    public async Task NothingIsSentWhenNoConnectionMayRun()
    {
        var never = new Stub((_, _) => throw new Exception("Unexpected request"));
        using var http = new HttpClient(never);
        var filtered = new HerrickAI(new() { OpenAI = Api(false), Claude = Api(false), Grok = Api() }, http)
        {
            CanUse = _ => false
        };
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => filtered.QueryAsync("x"));
        Assert.True(e.Attempts.Count == 3, "Pay-as-you-go gate, preflight and aggregate failure");
        var snapshot = await new HerrickAI(new()
        {
            OpenAI = Api(false), Grok = new("m", Api: [new(Var("HERRICK_AI_UNSET_KEY"))]),
            Ollama = new("local-model")
        }, http).GetAvailabilityAsync(refresh: true);
        Assert.True(snapshot.Select(a => $"{a.Route.Id}:{a.Status}").SequenceEqual(
                ["ollama:available", "openai-api:pay-as-you-go not allowed", "grok-api:key unavailable"]),
            "Availability lists every connection in order without sending a prompt");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HerrickAI(new() { Grok = Api() }, http).QueryAsync("x", new CancellationToken(true)));
        Assert.True(never.Calls == 0, "Caller cancellation stops all routes");
    }

    [Fact]
    public async Task AnApiAnswersOnceThePlanIsUsedUp()
    {
        var path = Path.Combine(Folder, "ai.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { openai = Api(), gemini = Cli() }));
        var stub = new Stub((_, _) => Ok(Good));
        using var http = new HttpClient(stub);
        var client = new HerrickAI(Settings.Load(path), http);
        const string Limit = "HERRICK_AI_LIMIT_TEST";
        try
        {
            Environment.SetEnvironmentVariable(Limit, "exhausted");
            var first = await client.QueryAsync("hello");
            var second = await client.QueryAsync("hello again");
            Assert.True(first.Provider == "openai" && first.Attempts is
                [{ Id: "gemini-cli", Status: "allowance exhausted", Skipped: true },
                 { Id: "openai-api", Status: "ok", PayAsYouGo: true }] &&
                second.Attempts[0] is { Id: "gemini-cli", Skipped: true } && second.Provider == "openai" && stub.Calls == 2,
                "The plan goes first, and once it's used up an API that may charge answers until the plan resets");
        }
        finally { Environment.SetEnvironmentVariable(Limit, null); }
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
        var vision = new HerrickAI(new() { Claude = Api(), Gemini = Api(), AzureFoundry = Api(endpoint: Var(Url)) }, http);
        var house = await vision.QueryAsync("color?", [image]);
        Assert.True(house.Text == "{\"color\":\"red\"}" && house.Provider == "azureFoundry" &&
            house.Attempts[0].Status == "HTTP 503" && house.Attempts[1].Status == "HTTP 503",
            "Multimodal requests fail over to the next configured provider");
        Assert.True(house.Usage is { InputTokens: 12, OutputTokens: 4 }, "Winning provider reports tokens");
    }

    [Fact]
    public async Task AnOpenAICompatibleApiIsReachedAtItsBaseUrlWithItsKey()
    {
        var sent = new List<string>();
        using var http = new HttpClient(new Stub((req, _) =>
        {
            sent.Add($"{req.RequestUri!.AbsoluteUri} {req.Headers.Authorization}");
            return Ok("""{"model":"reported","choices":[{"finish_reason":"stop","message":{"content":"hello"}}],"usage":{"prompt_tokens":10,"completion_tokens":4}}""");
        }));
        foreach (var endpoint in new[] { "https://stub.invalid/api/v1", "https://stub.invalid/api/v1/",
            "https://stub.invalid/api/v1/chat/completions" })
        {
            var reply = await new HerrickAI(new() { OpenAICompatible = Api(endpoint: endpoint) }, http).QueryAsync("hi");
            Assert.True(reply is { Text: "hello", Model: "reported", Usage: { InputTokens: 10, OutputTokens: 4 } } &&
                reply.Route.Id == "openaiCompatible-api", "An OpenAI-compatible API answers, with its model and tokens");
        }
        Assert.True(sent.Count == 3 && sent.All(line => line == "https://stub.invalid/api/v1/chat/completions Bearer offline"),
            "The base URL, with or without its last slash, or the whole URL, gets the key as a bearer token");

        var plain = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickAI(new() { OpenAICompatible = Api(endpoint: "http://stub.invalid/v1") }, http).QueryAsync("hi"));
        Assert.True(plain.Attempts is [{ Status: "expected an HTTPS endpoint" }] && sent.Count == 3,
            "A key never goes over plain HTTP");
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
            claude.Limits is [{ Name: "5-hour", Remaining: 75, Unit: LimitUnit.Percent }, { Name: "7-day opus", Remaining: 97.9 }],
            "ClaudeCode.Cli simulated plan windows and usage, named as Codex names its windows, 0.021 used as 97.9% left");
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
    public async Task PlansGoBeforePayAsYouGo()
    {
        var ordered = new HerrickAI(new() { OpenAI = Api(null), Gemini = Cli() })
        {
            CanUse = _ => false
        };
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => ordered.QueryAsync("order"));
        Assert.True(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-cli", "openai-api"]),
            "A plan written after an API is still tried first");

        const string Limit = "HERRICK_AI_LIMIT_TEST";
        try
        {
            // Grok is used up but pays for overage; Claude Code still has its plan.
            Environment.SetEnvironmentVariable(Limit, "overage");
            var planFirst = await new HerrickAI(new() { Grok = Cli(), Claude = Cli(), AllowPayAsYouGo = true }).QueryAsync("hello");
            Assert.True(planFirst.Provider == "claude" && planFirst.Attempts is [{ Id: "claude-cli", PayAsYouGo: false }],
                "A plan with allowance goes before another plan's paid overage");
            var overage = await new HerrickAI(new() { Grok = Cli(), Gemini = Cli(), AllowPayAsYouGo = true }).QueryAsync("hello");
            Assert.True(overage.Provider == "grok" && overage.Attempts is
                [{ Id: "gemini-cli", Status: "allowance exhausted", Skipped: true }, { Id: "grok-cli", Status: "ok", PayAsYouGo: true }],
                "Paid overage is tried after the plans, and its attempt is marked pay-as-you-go");
            var own = await new HerrickAI(new() { Grok = new("test-model", "low", Cli: [new(FakeCli.Exe, AllowPayAsYouGo: true)]) })
                .QueryAsync("hello");
            var refused = await Assert.ThrowsAsync<UnavailableException>(() => new HerrickAI(new()
            {
                Grok = new("test-model", "low", Cli: [new(FakeCli.Exe, AllowPayAsYouGo: false)]), AllowPayAsYouGo = true
            }).QueryAsync("hello"));
            Assert.True(own.Attempts is [{ Id: "grok-cli", Status: "ok", PayAsYouGo: true }] &&
                refused.Attempts is [{ Id: "grok-cli", Status: "allowance exhausted" }],
                "A cli's own allowPayAsYouGo decides its paid overage, whatever the file allows");
        }
        finally { Environment.SetEnvironmentVariable(Limit, null); }
    }

    [Fact]
    public async Task WaitingForAvailabilityAnswersOnceAConnectionReopens()
    {
        var calls = 0;
        using var http = new HttpClient(new Stub((_, _) =>
        {
            if (++calls > 1) return Ok(Good);
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return limited;
        }));
        var client = new HerrickAI(new() { OpenAI = Api() }, http) { WaitForAvailability = true };
        var failed = await Assert.ThrowsAsync<UnavailableException>(() => client.QueryAsync("one"));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var answer = await client.QueryAsync("two");
        Assert.True(failed.Attempts is [{ Status: "HTTP 429", Skipped: false }] && answer.Provider == "openai" &&
            calls == 2 && timer.Elapsed >= TimeSpan.FromSeconds(0.5),
            "A prompt that was sent and failed still throws, and one that nothing could take waits until it can");

        var budget = new ProviderSettings("test-model", "low",
            Api: [new(Var(Key), AllowPayAsYouGo: true, MonthlyBudget: 5)], Price: new(Input: 2, Output: 10));
        var spent = new HerrickAI(new() { OpenAI = budget }, http) { SpentThisMonth = _ => 5, WaitForAvailability = true };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => spent.QueryAsync("three", cancel.Token));
        var refused = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickAI(new() { OpenAI = Api(false) }, http) { WaitForAvailability = true }.QueryAsync("four"));
        Assert.True(refused.Attempts is [{ Status: "pay-as-you-go not allowed" }] && calls == 2,
            "A wait can be cancelled, and nothing waits for a connection that won't open by itself");
    }
}
