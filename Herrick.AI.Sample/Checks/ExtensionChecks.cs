using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI;

static partial class Checks
{
    static async Task<Result> Response(string text)
    {
        var doc = JsonNode.Parse(Good)!;
        doc["output"]![0]!["content"]![0]!["text"] = text;
        using var http = new HttpClient(new Stub((_, _) => Ok(doc.ToJsonString())));
        return await new HerrickAI(new() { Grok = Api() }, http).QueryAsync("Return JSON.");
    }

    static async Task CheckExtensions(string folder)
    {
        var valid = """{"inside":"```json [1] ```","text":"ok"}""";
        Check((await Response(valid)).AsJson() == valid, "Valid JSON stays unchanged");
        var examples = new[] { "```json\n{color:'red',}\n```", "Answer: {color:'red'}",
            "'''json\n{'color':'red'}\n'''", JsonSerializer.Serialize("{\"color\":\"red\"}") };
        foreach (var example in examples)
            Check(JsonSerializer.Deserialize<House>((await Response(example)).AsJson(), JsonSerializerOptions.Web)?.Color == "red",
                "Optional cleanup handles wrappers and common JSON mistakes");
        foreach (var bad in new[] { "", "nothing", "{bad:", "{} {}", "[}" })
        {
            // An empty response is rejected by routing before a Result can be returned.
            if (bad == "") continue;
            var response = await Response(bad);
            try { response.AsJson(); throw new Exception("Expected invalid JSON"); }
            catch (JsonException) { Check(true, "Malformed JSON cleanup fails without another model request"); }
        }

        var raw = "```json\n{color:'red',}\n```";
        var doc = JsonNode.Parse(Good)!;
        doc["output"]![0]!["content"]![0]!["text"] = raw;
        var stub = new Stub((_, body) =>
        {
            var sent = JsonNode.Parse(body)!;
            if (sent["text"] != null || sent["response_format"] != null || sent["instructions"] != null ||
                !body.Contains("Return JSON"))
                throw new Exception("Prompt must control the output format");
            return Ok(doc.ToJsonString());
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { Grok = Api(), LogToFile = true, LogDirectory = folder }, http);
        var result = await client.QueryAsync("Return JSON with a color property.");
        Check(result.Text == raw && result.JsonRepair == null, "QueryAsync returns the provider's original text");
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => result.AsJson())));
        Check(result.JsonRepair != null && result.Text == raw && stub.Calls == 1,
            "Optional JSON cleanup is cached per response and never resubmits");
        var lines = File.ReadAllLines(client.LogPath!);
        Check(lines.Length == 3 && lines.Select(l => JsonNode.Parse(l)!["requestId"]!.ToString()).Distinct().Count() == 1 &&
            lines.All(l => !l.Contains("Return JSON") && !l.Contains("color:")),
            "Diagnostics record one cleanup and exclude prompts and answers");

        foreach (var config in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
        {
            var cli = new HerrickAI(config) { FetchQuota = true };
            var answer = await cli.QueryAsync("hello");
            Check(answer.Usage?.TotalTokens == 15 && answer.Limits?[0] is { Unit: LimitUnit.Percent } limit &&
                limit.Remaining == (answer.Provider == "gemini" ? 80 : 75), answer.Provider + " CLI token counts and plan quota");
        }
        var ordered = new HerrickAI(new()
        {
            Gemini = Cli(), Grok = Cli(), FoundryLocal = new("auto", Local: new())
        }) { CanUse = _ => false };
        for (int i = 0; i < 3; i++)
        {
            try { await ordered.QueryAsync("order"); throw new Exception("Expected preflight skips"); }
            catch (UnavailableException e)
            {
                Check(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-local", "grok-local", "foundryLocal-local"]),
                    "Only configured connections are tried in the same order on each call");
            }
        }

        await CheckTypedRequests();
        await CheckPrompts(folder);
        await CheckBillingOrder();
        CheckDependencyInjection(folder);
        await CheckBatches(folder);
        await CheckCliImages(folder);
        await CheckStatelessCalls();
        await CheckCodexQuota(folder);
        await CheckProviderQuotas(folder);
        await CheckLocalServers();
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
                    Ollama = new("on-device", Local: new()) } :
                    new Settings { Grok = Cli(), Ollama = new("on-device", Local: new()) };
                var client = new HerrickAI(settings, http) { Clock = clock };
                var started = new List<string>();
                client.OnAttemptStarting = r => started.Add(r.Id);
                var first = await client.QueryAsync("hello");
                var second = await client.QueryAsync("hello again");
                Check(first.Provider == "ollama" && first.Attempts[0].Status == "allowance exhausted" &&
                    first.Attempts[0].Skipped && second.Attempts[0] is { Status: "allowance exhausted", Skipped: true } &&
                    started.All(id => id == "ollama-local") && File.ReadAllLines(trace).Length == 1,
                    name + " queries quota first and skips inference until the reported reset");
                Environment.SetEnvironmentVariable(names[0], null);
                clock.Time = DateTimeOffset.FromUnixTimeSeconds(2000000001);
                var renewed = await client.QueryAsync("renewed");
                var again = await client.QueryAsync("again");
                // One check while exhausted, one after the reset; the answered prompts reuse that reading.
                Check(renewed.Provider == name && again.Provider == name && File.ReadAllLines(trace).Length == 2,
                    name + " rechecks after the reset and reuses the reading between calls");

                Environment.SetEnvironmentVariable(names[0], "unavailable");
                var unknown = await new HerrickAI(settings, http).QueryAsync("hello");
                Check(unknown.Provider == name, name + " attempts normally when the quota query fails");
            }

            Environment.SetEnvironmentVariable(names[0], "overage");
            var blocked = (await new HerrickAI(new() { Grok = Cli() }).GetAvailabilityAsync()).Single();
            var overage = await new HerrickAI(new() { Grok = Cli(), AllowMetered = true }).QueryAsync("hello");
            Check(blocked.Status == "allowance exhausted" && overage.Provider == "grok",
                "Grok pay-as-you-go overage counts as metered use");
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
            var api = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, apiHttp) { Clock = apiClock };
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
            var clock = new Clock();
            var client = new HerrickAI(new() { OpenAI = Cli() }) { Clock = clock };
            var first = (await client.GetAvailabilityAsync()).Single();
            var cached = (await client.GetAvailabilityAsync()).Single();
            clock.Time = clock.Time.AddSeconds(1);
            var fresh = (await client.GetAvailabilityAsync(refresh: true)).Single();
            Check(first is { IsAvailable: true, Route.Id: "openai-local" } && first.Limits is
                [{ Name: "5-hour", Remaining: 75, Unit: LimitUnit.Percent }, { Name: "7-day", Remaining: 99 },
                 { Name: "credits", Remaining: 0, Unit: LimitUnit.Credits }] &&
                first.Limits[0].ResetsAt == DateTimeOffset.FromUnixTimeSeconds(2000000000),
                "Codex app server reports windows, Unix reset times and credits without inference");
            Check(cached.CheckedAt == first.CheckedAt && fresh.CheckedAt == clock.Time,
                "Availability reuses a reading for a minute and refreshes on request");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { await client.GetAvailabilityAsync(ct: cancelled.Token); throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { Check(true, "Availability checks honor cancellation"); }

            using var http = new HttpClient(new Stub((_, _) => Ok(Good)));
            Environment.SetEnvironmentVariable(quotaEnv, "exhausted");
            var separate = new HerrickAI(new() { OpenAI = Cli() });
            Check((await separate.GetAvailabilityAsync()).Single() is
                    { IsAvailable: false, Status: "allowance exhausted", Limits: [{ Remaining: 0 }, ..] } exhausted &&
                exhausted.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000100000) &&
                (await client.GetAvailabilityAsync()).Single().Limits[0].Remaining == 75,
                "A new client reads afresh while the original instance keeps its cached reading");
            Environment.SetEnvironmentVariable(quotaEnv, null);
            Check((await separate.GetAvailabilityAsync(refresh: true)).Single().IsAvailable,
                "A fresh reading replaces the old one, so a refresh can lift exhaustion");
            Environment.SetEnvironmentVariable(quotaEnv, "exhausted");
            var limited = new HerrickAI(new() { OpenAI = Cli(), Grok = Api(), FetchQuota = true }, http);
            // Keep the fallback out of this exhaustion-only check.
            limited.CanUse = r => r.Provider == "openai";
            try { await limited.QueryAsync("prompt"); throw new Exception("Expected exhausted provider"); }
            catch (UnavailableException e)
            {
                var attempt = e.Attempts.Single(a => a.Id == "openai-local");
                Check(attempt.Skipped && attempt.Status == "allowance exhausted" &&
                    attempt.RetryAt == DateTimeOffset.FromUnixTimeSeconds(2000100000) &&
                    attempt.Limits?.Count == 3, "Exhausted Codex waits for the later reset of both windows");
            }
            var cooled = new List<Attempt>();
            limited.OnAttempt = cooled.Add;
            try { await limited.QueryAsync("another prompt"); } catch (UnavailableException) { }
            Check(cooled.Single(a => a.Id == "openai-local") is { Status: "allowance exhausted", Skipped: true },
                "Known Codex exhaustion is skipped until its reset");

            var started = new List<string>();
            var fallback = new HerrickAI(new()
            {
                OpenAI = Cli(), Grok = Cli(), LogToFile = true,
                LogDirectory = Path.Combine(folder, "quota-preflight")
            });
            fallback.OnAttemptStarting = r => started.Add(r.Id);
            var result = await fallback.QueryAsync("prompt");
            Check(fallback.FetchQuota && result.Provider == "grok" &&
                started.SequenceEqual(["grok-local"]) &&
                result.Attempts[0] is { Id: "openai-local", Skipped: true, Status: "allowance exhausted" },
                "Quota checks are on by default and exhausted Codex falls back without inference");
            var records = File.ReadLines(fallback.LogPath!).Select(l => JsonNode.Parse(l)!).ToArray();
            Check(records[0]["kind"]?.ToString() == "quota" &&
                records[1]["kind"]?.ToString() == "attempt" &&
                records[1]["details"]?["status"]?.ToString() == "allowance exhausted" &&
                records.Select(r => r["requestId"]?.ToString()).Distinct().Count() == 1 &&
                !records.Any(r => r["kind"]?.ToString() == "start" && r["details"]?["id"]?.ToString() == "openai-local"),
                "Quota and skip are logged before fallback with the same request ID");

            Environment.SetEnvironmentVariable(quotaEnv, "unavailable");
            var unknown = new HerrickAI(new() { OpenAI = Cli(), Grok = Cli() });
            var unknownStarted = new List<string>();
            unknown.OnAttemptStarting = r => unknownStarted.Add(r.Id);
            var unknownResult = await unknown.QueryAsync("prompt");
            Check(unknownResult.Provider == "grok" && unknownStarted.SequenceEqual(["openai-local", "grok-local"]),
                "Unavailable quota allows normal attempts and failure still falls back");

            Environment.SetEnvironmentVariable(quotaEnv, "credits");
            var noCredits = (await new HerrickAI(new() { OpenAI = Cli() }).GetAvailabilityAsync()).Single();
            var creditClient = new HerrickAI(new() { OpenAI = Cli(), AllowMetered = true });
            // The mock exec rejects text-only inference. Reaching it proves quota preflight allowed credits.
            var tried = false;
            creditClient.OnAttemptStarting = _ => tried = true;
            try { await creditClient.QueryAsync("prompt"); } catch (UnavailableException) { }
            Check(noCredits.Status == "allowance exhausted" && tried,
                "Codex credits after a full window count as metered use");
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
        var client = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http);
        var first = await client.QueryAsync("My name is Andrew.");
        var second = await client.QueryAsync("What is my name?");
        Check(first.Attempts[^1].RequestId != second.Attempts[^1].RequestId &&
            first.Provider == "openai" && second.Provider == "grok",
            "Reusing one client sends independent requests and retains fallback state");
        Check(bodies.Count == 3 && bodies.Skip(1).All(b =>
            b["previous_response_id"] == null && b["conversation"] == null &&
            (bool?)b["store"] == false && b["input"] is JsonArray { Count: 1 } &&
            b["input"]![0]!["content"]![0]!["text"]!.ToString() == "What is my name?"),
            "Only the current prompt reaches the first provider and its fallback");
        Check(typeof(HerrickAI).GetMethods().Where(m => m.Name == "QueryAsync")
            .All(m => m.GetParameters()[0].ParameterType == typeof(string) || m.GetParameters()[0].ParameterType == typeof(Prompt)),
            "Public requests take one prompt, as a string or a Prompt, and never a conversation");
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
                    Check(body.Contains("on-device") && !body.Contains("format"), "Ollama selects an installed model and forwards the prompt");
                    return Ok("""{"model":"on-device","done":true,"message":{"content":"{\"color\":\"blue\"}"},"prompt_eval_count":24,"eval_count":6}""");
                case "/openai/loadedmodels": return Ok("""["local-phi"]""");
                case "/v1/chat/completions":
                    Check(body.Contains("local-phi"), "Foundry Local uses the loaded model ID");
                    return Ok("""{"choices":[{"finish_reason":"stop","message":{"content":"hello"}}]}""");
                default: return new(HttpStatusCode.NotFound);
            }
        });
        using var http = new HttpClient(stub);
        var ollama = new HerrickAI(new() { Ollama = new("auto", Local: new()) }, http);
        var typed = await ollama.QueryAsync("Return JSON with a color.");
        Check(typed.Text.Contains("blue") && typed.Usage?.TotalTokens == 30, "Ollama text result and usage");
        var foundry = new HerrickAI(new()
        {
            FoundryLocal = new("auto", Local: new(Endpoint: "http://127.0.0.1:54321/v1"))
        }, http);
        var result = await foundry.QueryAsync("hello");
        Check(result.Text == "hello" && result.Model == "local-phi" && result.Provider == "foundryLocal", "Foundry Local inference");
        var discovered = new HerrickAI(new()
        {
            FoundryLocal = new("auto", Local: new(CliPath: Environment.ProcessPath))
        }, http);
        var auto = await discovered.QueryAsync("hello");
        Check(auto.Model == "local-phi" && AttemptLog.Format(auto.Attempts.Single()).Contains("local-phi"),
            "Foundry CLI discovery skips embedding models and reports the loaded chat model");
        try
        {
            _ = new HerrickAI(new() { Ollama = new("test", Local: new(Endpoint: "https://remote.invalid")) }, http);
            throw new Exception("Unexpected remote endpoint");
        }
        catch (ArgumentException) { Check(true, "Local model endpoints must use loopback"); }
    }

}
