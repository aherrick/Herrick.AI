using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

static partial class Checks
{
    static ChatResponse Response(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    static async Task CheckExtensions(string folder)
    {
        var valid = """{"inside":"```json [1] ```","text":"\u263a"}""";
        Check(Response(valid).AsJson() == valid, "Valid JSON containing Markdown stays unchanged");
        var doubleEncoded = Response(JsonSerializer.Serialize(valid));
        Check(doubleEncoded.AsJson() == valid && doubleEncoded.AsJson<string>() == valid,
            "Unwrap double encoding and preserve requested string values");
        var examples = new[]
        {
            "```json\n{\"color\":\"red\"}\n```",
            "Here you go: ```json {color:'red',} ``` Done.",
            "\'\'\'json\n{'color':'red'}\n\'\'\'",
            "Answer: {color: 'red'} Hope this helps.",
            """'{"color":"red"}'""",
            """{"color":"red""" + "\""
        };
        Check(examples.All(s => Response(s).AsJson<House>().Color == "red"),
            "Fences, prose, quotes, keys, trailing commas and missing closing braces");
        Check(Response("{items: [{text:'\\u263a'},").AsJson<JsonElement>()
            .GetProperty("items")[0].GetProperty("text").GetString() == "\u263a", "Nested brackets and Unicode");
        Check(new[] { "", "nothing", "{bad:", "{a:'cut", "{} {}", "[}", new string('[', 100) }
            .All(s => !Response(s).TryAsJson<JsonElement>(out _)), "Reject incomplete, ambiguous or excessively deep data");

        var raw = "```json\n{color:'red',}\n```";
        var reply = JsonSerializer.Serialize(new
        {
            status = "completed", model = "reported",
            output = new[] { new { type = "message", content = new[] { new { text = raw } } } },
            usage = new { input_tokens = 12, output_tokens = 5, cost_in_usd_ticks = 12345678 }
        });
        var stub = new Stub((_, _) => Ok(reply));
        using var http = new HttpClient(stub);
        var client = new AiClient(new Settings { Grok = Api(), LogToFile = true, LogDirectory = folder }, http);
        var response = await client.ChatAsync("private prompt", ResponseFormat.Json);
        var details = response.GetRoutingDetails();
        Check(response.Text == raw && details.JsonRepair == null && details.CostUsd == 0.0012345678m &&
            response.Usage?.TotalTokenCount == 17, "ChatAsync preserves raw output, token counts and reported cost");
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => response.AsJson<House>())));
        Check(response.TryAsJson<House>(out var house) && house?.Color == "red" &&
            details.JsonRepair != null && response.Text == raw && stub.Calls == 1, "Lazy shared repair is thread-safe");
        var lines = File.ReadAllLines(client.LogPath!);
        Check(lines.Length == 3 && lines.Select(l => JsonNode.Parse(l)!["requestId"]!.GetValue<string>()).Distinct().Count() == 1 &&
            lines.All(l => !l.Contains("private prompt") && !l.Contains("red'") && !l.Contains("offline")) &&
            lines[1].Contains("costUsd") && lines[2].Contains("removed wrapper"), "Log contains one repair and no request, response or key");
        var typed = await client.QueryAsync<House>("color", Schema);
        Check(typed.Data.Color == "red" && typed.Text == raw && typed.Attempts[0].JsonRepair != null,
            "Schema validation runs after cleanup and retains original text");
        using IChatClient chat = new HerrickChatClient(client);
        var structured = await chat.GetResponseAsync<House>("color");
        Check(structured.Result.Color == "red" && structured.GetRoutingDetails().Provider == "grok",
            "Microsoft structured output and Herrick routing metadata");

        foreach (var config in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
        {
            var cli = new AiClient(config) { FetchQuota = true };
            var answer = await cli.QueryAsync("hello");
            Check(answer.Usage?.TotalTokens == 15 && answer.Limits?[0].Remaining == (answer.Provider == "gemini" ? "80" : "75"),
                answer.Provider + " CLI token counts and plan quota");
        }
        var ordered = new AiClient(new()
        {
            Gemini = Cli(), Grok = Cli(), FoundryLocal = new("auto", Local: new(Order: 1)),
            OpenAI = new("test-model", Local: new(Enabled: false)),
            Ollama = new("auto", Local: new(Enabled: false))
        }) { CanUse = _ => false };
        for (int i = 0; i < 3; i++)
        {
            try { await ordered.QueryAsync("order"); throw new Exception("Expected preflight skips"); }
            catch (UnavailableException e)
            {
                Check(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-local", "grok-local", "foundryLocal-local"]),
                    "Only enabled connections are tried in the same configured order on each call");
            }
        }

        await CheckStatelessCalls();
        await CheckCodexQuota(folder);
        await CheckProviderQuotas(folder);
        await CheckLocalServers();
        await CheckRegistration();
    }

    static async Task CheckProviderQuotas(string folder)
    {
        var names = new[] { "HERRICK_AI_LIMIT_TEST", "HERRICK_AI_USAGE_TRACE" };
        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            using var http = new HttpClient(new Stub((_, _) =>
                Ok("""{"done":true,"model":"on-device","message":{"content":"fallback"}}""")));
            foreach (var name in new[] { "gemini", "grok" })
            {
                var trace = Path.Combine(folder, name + "-usage.txt");
                Environment.SetEnvironmentVariable(names[1], trace);
                Environment.SetEnvironmentVariable(names[0], "exhausted");
                var clock = new Clock();
                var settings = name == "gemini" ? new Settings { Gemini = Cli(),
                    Ollama = new("on-device", Local: new(Order: 1)) } :
                    new Settings { Grok = Cli(), Ollama = new("on-device", Local: new(Order: 1)) };
                var client = new AiClient(settings, http) { Clock = clock };
                var started = new List<string>();
                client.OnAttemptStarting = r => started.Add(r.Id);
                var first = await client.QueryAsync("hello");
                var second = await client.QueryAsync("hello again");
                Check(first.Provider == "ollama" && first.Attempts[0].Status == "allowance exhausted" &&
                    first.Attempts[0].Skipped && second.Attempts[0].Status == "cooldown" &&
                    started.All(id => id == "ollama-local") && File.ReadAllLines(trace).Length == 1,
                    name + " queries quota first and skips inference until the reported reset");
                Environment.SetEnvironmentVariable(names[0], null);
                clock.Time = DateTimeOffset.FromUnixTimeSeconds(2000000001);
                var renewed = await client.QueryAsync("renewed");
                var again = await client.QueryAsync("again");
                Check(renewed.Provider == name && again.Provider == name && File.ReadAllLines(trace).Length == 4,
                    name + " rechecks after reset, refreshes after inference and caches between calls");

                Environment.SetEnvironmentVariable(names[0], "unavailable");
                var unknown = await new AiClient(settings, http).QueryAsync("hello");
                Check(unknown.Provider == name, name + " attempts normally when the quota query fails");
            }

            Environment.SetEnvironmentVariable(names[0], "overage");
            var creditResult = await new AiClient(new() { Grok = Cli() }).QueryAsync("hello");
            Check(creditResult.Provider == "grok", "Grok allowance exhaustion permits reported paid overage");
            Environment.SetEnvironmentVariable(names[0], null);
            var apiClock = new Clock();
            var apiStub = new Stub((request, _) =>
            {
                var response = Ok(Good);
                if (request.RequestUri!.Host == "api.openai.com")
                {
                    response.Headers.Add("x-ratelimit-remaining-tokens", "0");
                    response.Headers.Add("x-ratelimit-reset-tokens", "1m20s");
                }
                return response;
            });
            using var apiHttp = new HttpClient(apiStub);
            var api = new AiClient(new() { OpenAI = Api(), Grok = Api() }, apiHttp) { Clock = apiClock };
            await api.QueryAsync("first");
            var limited = await api.QueryAsync("second");
            Check(limited.Provider == "grok" && limited.Attempts[0] is { Skipped: true, Status: "allowance exhausted" } &&
                limited.Attempts[0].RetryAt == apiClock.Time.AddSeconds(80) && apiStub.Calls == 2,
                "API preflight uses known response headers without another inference call");
            apiClock.Time = apiClock.Time.AddSeconds(81);
            Check((await api.QueryAsync("third")).Provider == "openai" && apiStub.Calls == 3,
                "API route is retried after its response-header reset delay");
        }
        finally { foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }

    static async Task CheckCodexQuota(string folder)
    {
        const string quotaEnv = "HERRICK_AI_QUOTA_TEST";
        var previous = Environment.GetEnvironmentVariable(quotaEnv);
        try
        {
            Environment.SetEnvironmentVariable(quotaEnv, null);
            var client = new AiClient(new() { OpenAI = Cli() });
            var first = await client.GetCodexUsageAsync();
            var cached = await client.GetCodexUsageAsync();
            var fresh = await client.GetCodexUsageAsync(refresh: true);
            Check(first.PlanType == "plus" && first.Primary is { RemainingPercent: 75, WindowDurationMins: 300 } &&
                first.Primary.ResetsAt == DateTimeOffset.FromUnixTimeSeconds(2000000000) &&
                first.Credits?.Balance == "0" && first.AvailableResetCredits == 2,
                "Quota-only Codex RPC returns windows, Unix reset times, balance and reset credits");
            Check(ReferenceEquals(first, cached) && !ReferenceEquals(first, fresh),
                "Codex quota cache supports explicit refresh");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await client.GetCodexUsageAsync(ct: cancelled.Token); throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { Check(true, "Quota lookup honors cancellation"); }

            using var http = new HttpClient(new Stub((_, _) => Ok(Good)));
            Environment.SetEnvironmentVariable(quotaEnv, "exhausted");
            var limited = new AiClient(new() { OpenAI = Cli(), Grok = Api(), FetchQuota = true }, http);
            // API modes run first in grouped settings. Skip the API once to inspect exhausted Codex.
            limited.CanUse = r => r.Provider == "openai";
            try { await limited.QueryAsync("prompt"); throw new Exception("Expected exhausted provider"); }
            catch (UnavailableException e)
            {
                var attempt = e.Attempts.Single(a => a.Id == "openai-local");
                Check(attempt.Skipped && attempt.Status == "Codex allowance exhausted" &&
                    attempt.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000100000) &&
                    attempt.Limits?.Length == 3, "Exhausted Codex waits for the later reset of both windows");
            }
            var cooled = new List<Attempt>();
            limited.Log = cooled.Add;
            try { await limited.QueryAsync("another prompt"); } catch (UnavailableException) { }
            Check(cooled.Single(a => a.Id == "openai-local").Status == "cooldown",
                "Known Codex exhaustion uses operational cooldowns");

            var started = new List<string>();
            var fallback = new AiClient(new()
            {
                OpenAI = Cli(), Grok = Cli(), LogToFile = true,
                LogDirectory = Path.Combine(folder, "quota-preflight")
            });
            fallback.OnAttemptStarting = r => started.Add(r.Id);
            var result = await fallback.QueryAsync("prompt");
            Check(fallback.FetchQuota && result.Provider == "grok" &&
                started.SequenceEqual(["grok-local"]) &&
                result.Attempts[0] is { Id: "openai-local", Skipped: true, Status: "Codex allowance exhausted" },
                "Quota checks are on by default and exhausted Codex falls back without inference");
            var records = File.ReadLines(fallback.LogPath!).Select(l => JsonNode.Parse(l)!).ToArray();
            Check(records[0]["kind"]?.ToString() == "quota" &&
                records[1]["kind"]?.ToString() == "attempt" &&
                records[1]["details"]?["status"]?.ToString() == "Codex allowance exhausted" &&
                records.Select(r => r["requestId"]?.ToString()).Distinct().Count() == 1 &&
                !records.Any(r => r["kind"]?.ToString() == "start" && r["details"]?["id"]?.ToString() == "openai-local"),
                "Quota and skip are logged before fallback with the same request ID");

            Environment.SetEnvironmentVariable(quotaEnv, "unavailable");
            var unknown = new AiClient(new() { OpenAI = Cli(), Grok = Cli() });
            var unknownStarted = new List<string>();
            unknown.OnAttemptStarting = r => unknownStarted.Add(r.Id);
            var unknownResult = await unknown.QueryAsync("prompt");
            Check(unknownResult.Provider == "grok" && unknownStarted.SequenceEqual(["openai-local", "grok-local"]),
                "Unavailable quota allows normal attempts and failure still falls back");

            Environment.SetEnvironmentVariable(quotaEnv, "credits");
            var creditClient = new AiClient(new() { OpenAI = Cli(), FetchQuota = true });
            // The mock exec rejects text-only inference. Reaching it proves quota preflight allowed credits.
            var tried = false;
            creditClient.OnAttemptStarting = _ => tried = true;
            try { await creditClient.QueryAsync("prompt"); } catch (UnavailableException) { }
            Check(tried, "A full subscription window with reported credits can still be attempted");
        }
        finally { Environment.SetEnvironmentVariable(quotaEnv, previous); }
    }

    static async Task CheckStatelessCalls()
    {
        var bodies = new List<JsonNode>();
        var stub = new Stub((_, body) =>
        {
            bodies.Add(JsonNode.Parse(body)!);
            return bodies.Count == 2 ? new(HttpStatusCode.TooManyRequests) : Ok(Good);
        });
        using var http = new HttpClient(stub);
        using IChatClient chat = new HerrickChatClient(new AiClient(new() { OpenAI = Api(), Grok = Api() }, http));
        var first = await chat.GetResponseAsync("My name is Andrew.", new ChatOptions { Instructions = "Answer briefly." });
        var second = await chat.GetResponseAsync("What is my name?");
        Check(first.ConversationId == null && second.ConversationId == null && first.ResponseId != second.ResponseId &&
            first.GetRoutingDetails().Provider == "openai" && second.GetRoutingDetails().Provider == "grok",
            "Each call gets a new request ID and no conversation ID, including failover");
        Check(bodies.Count == 3 && bodies[0]["instructions"]?.ToString() == "Answer briefly." &&
            bodies.Skip(1).All(b => b["instructions"] == null && b["previous_response_id"] == null &&
                b["conversation"] == null && (bool?)b["store"] == false && b["input"] is JsonArray { Count: 1 } &&
                b["input"]![0]!["content"] is JsonArray { Count: 1 } content &&
                content[0]!["text"]!.ToString() == "What is my name?"),
            "Only the current prompt reaches both the same provider and the fallback");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in chat.GetStreamingResponseAsync("New prompt")) updates.Add(update);
        Check(updates.Count > 0 && updates.All(u => u.ConversationId == null) && bodies.Count == 4 &&
            bodies[^1]["input"]![0]!["content"]![0]!["text"]!.ToString() == "New prompt",
            "Buffered streaming stays independent and respects cooldowns");

        async Task Reject(ChatMessage[] messages, ChatOptions? options = null)
        {
            try { await chat.GetResponseAsync(messages, options); }
            catch (NotSupportedException) { return; }
            throw new Exception("Expected a stateless request validation error");
        }
        var user = new ChatMessage(ChatRole.User, "prompt");
        await Reject([user, new(ChatRole.Assistant, "old reply"), user]);
        await Reject([new(ChatRole.Assistant, "old reply"), user]);
        await Reject([user, user]);
        await Reject([user], new() { ConversationId = "previous" });
        await Reject([user], new() { AllowBackgroundResponses = true });
        Check(stub.Calls == 4, "History and conversation options are rejected before provider calls");
    }

    static async Task CheckLocalServers()
    {
        var stub = new Stub((req, body) =>
        {
            if (!req.RequestUri!.IsLoopback || req.Headers.Authorization != null || req.Headers.Contains("api-key"))
                throw new Exception("Unexpected local destination or credentials");
            switch (req.RequestUri.AbsolutePath)
            {
                case "/api/tags": return Ok("""{"models":[{"name":"skip-cloud"},{"name":"on-device"}]}""");
                case "/api/chat":
                    Check(body.Contains("on-device") && body.Contains("format"), "Ollama selects installed model and sends schema");
                    return Ok("""{"model":"on-device","done":true,"message":{"content":"{\"color\":\"blue\"}"},"prompt_eval_count":24,"eval_count":6}""");
                case "/openai/loadedmodels": return Ok("""["local-phi"]""");
                case "/v1/chat/completions":
                    Check(body.Contains("local-phi"), "Foundry Local uses the loaded model ID");
                    return Ok("""{"choices":[{"finish_reason":"stop","message":{"content":"hello"}}]}""");
                default: return new(HttpStatusCode.NotFound);
            }
        });
        using var http = new HttpClient(stub);
        var ollama = new AiClient(new() { Ollama = new("auto", Local: new()) }, http);
        var typed = await ollama.QueryAsync<House>("color", Schema);
        Check(typed.Data.Color == "blue" && typed.Usage?.TotalTokens == 30, "Ollama structured result and usage");
        var foundry = new AiClient(new()
        {
            FoundryLocal = new("auto", Local: new(Endpoint: "http://127.0.0.1:54321/v1"))
        }, http);
        var result = await foundry.QueryAsync("hello");
        Check(result.Data == "hello" && result.Model == "local-phi" && result.Provider == "foundryLocal", "Foundry Local inference");
        var discovered = new AiClient(new()
        {
            FoundryLocal = new("auto", Local: new(CliPath: Environment.ProcessPath))
        }, http);
        var auto = await discovered.QueryAsync("hello");
        Check(auto.Model == "local-phi" && AttemptLog.Format(auto.Attempts.Single()).Contains("local-phi"),
            "Foundry CLI discovery skips embedding models and reports the loaded chat model");
        try
        {
            _ = new AiClient(new() { Ollama = new("test", Local: new(Endpoint: "https://remote.invalid")) }, http);
            throw new Exception("Unexpected remote endpoint");
        }
        catch (ArgumentException) { Check(true, "Local model endpoints must use loopback"); }
    }

    static async Task CheckRegistration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HerrickAI:Providers:0:Type"] = "GrokBuild",
            ["HerrickAI:Providers:0:CliPath"] = Environment.ProcessPath,
            ["HerrickAI:Providers:0:Effort"] = "low",
            ["HerrickAI:Providers:0:Model"] = "test-model",
            ["HerrickAI:Providers:1:Type"] = "GrokBuild",
            ["HerrickAI:Providers:1:Model"] = "test-model",
            ["HerrickAI:Providers:1:CliPath"] = Environment.ProcessPath,
            ["HerrickAI:Providers:1:Effort"] = "low",
            ["HerrickAI:Providers:1:Id"] = "second"
        }).Build();
        using var services = new ServiceCollection().AddHerrickAI(config).BuildServiceProvider();
        var client = services.GetRequiredService<IChatClient>();
        var first = await client.GetResponseAsync("hello");
        Check(first.Text == "ok" && first.GetRoutingDetails().Attempts[0].Id == "grok-local",
            "DI registers IChatClient from ordered configuration");
        config["HerrickAI:Providers:0:Enabled"] = "false";
        config.Reload();
        var next = await client.GetResponseAsync("hello");
        Check(next.GetRoutingDetails().Attempts[0].Id == "second", "Configuration reload and multiple instances");
        config["HerrickAI:Providers:1:Type"] = "invalid";
        config.Reload();
        Check(((HerrickChatClient)client).ReloadError != null &&
            (await client.GetResponseAsync("hello")).Text == "ok", "Invalid reload retains the last working configuration");

        var grouped = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HerrickAI:Gemini:Model"] = "test-model",
            ["HerrickAI:Gemini:Effort"] = "low",
            ["HerrickAI:Gemini:Local:CliPath"] = Environment.ProcessPath
        }).Build();
        using var direct = HerrickAI.Create(grouped);
        Check((await direct.GetResponseAsync("hello")).GetRoutingDetails().Provider == "gemini",
            "Grouped provider settings work through IConfiguration");
    }
}
