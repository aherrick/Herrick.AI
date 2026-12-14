using Herrick.AI;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http.Headers;

static partial class Checks
{
    const string Key = "HERRICK_AI_OFFLINE_DUMMY";
    const string Url = "HERRICK_AI_OFFLINE_URL";
    const string Fixture = "HERRICK_AI_FIXTURE";
    const string Good = """{"status":"completed","model":"reported","output":[{"type":"message","content":[{"type":"output_text","text":"hello"}]}],"usage":{"input_tokens":10,"output_tokens":4}}""";
    record House(string Color);
    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
    }
    sealed class Stub(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            return respond(req, req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct));
        }
    }
    static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    static int passed;
    static void Check(bool success, string name)
    {
        if (!success) throw new Exception("Failed " + name);
        Console.WriteLine("PASS  " + name);
        passed++;
    }
    static ProviderSettings Api(bool metered = false, string? endpoint = null) =>
        new("test-model", "low", Api: new(Key, endpoint, metered));

    static ProviderSettings Cli() => new("test-model", "low", Local: new(Environment.ProcessPath!));

    static async Task CheckConfiguration(string path)
    {
        File.WriteAllText(path, """
            {
              "gemini": { "model": "a", "api": { "keyEnv": "KEY", "metered": false }, "local": {} },
              "claude": { "model": "b", "api": { "keyEnv": "KEY" }, "local": {} },
              "openai": { "model": "c", "api": { "keyEnv": "KEY" }, "local": {} }
            }
            """);
        var client = new HerrickAI(Settings.Load(path));
        client.CanUse = _ => false; // Never contact a provider, even with real keys in the environment.
        try { await client.QueryAsync("order"); throw new Exception("Expected preflight skips"); }
        catch (UnavailableException e)
        {
            Check(e.Attempts.Select(a => a.Id).SequenceEqual(new[] {
                "gemini-api", "gemini-local", "claude-api",
                "claude-local", "openai-api", "openai-local" }),
                "Providers follow their JSON position and omitted providers are never tried");
            Check(e.Attempts.Count(a => a.Status == "billing disabled") == 2,
                "Default spending policy skips metered APIs");
        }

        File.WriteAllText(path, """
            {
              "timeoutSeconds": 7,
              "openai": {
                "model": "shared",
                "api": { "keyEnv": "TEST_KEY" },
                "local": { "model": "custom", "effort": "high" }
              },
              "claude": { "model": "shared", "effort": "low", "local": {} }
            }
            """);
        var config = Settings.Load(path);
        var seen = new List<Route>();
        var inspect = new HerrickAI(config) { CanUse = r => { seen.Add(r); return false; } };
        try { await inspect.QueryAsync("settings"); throw new Exception("Expected preflight skips"); }
        catch (UnavailableException e)
        {
            Check(config.TimeoutSeconds == 7 && !config.AllowMetered &&
                e.Attempts[0] is { Model: "shared", Effort: null, Status: "billing disabled", Metered: true } &&
                seen is [{ Model: "custom", Effort: "high", Metered: false },
                    { Model: "shared", Effort: "low", Id: "claude-local" }],
                "Shared settings, overrides, omitted modes and safe defaults");
        }

        void Reject(string json, string name)
        {
            File.WriteAllText(path, json);
            try { new HerrickAI(Settings.Load(path)); }
            catch (Exception e) when (e is JsonException or ArgumentException) { Check(true, name); return; }
            throw new Exception("Expected rejection: " + name);
        }

        Reject("""{"grok":{"model":"a","local":{}},"grok":{"model":"b","local":{}}}""", "Reject duplicate provider");
        Reject("""{"unknown":{"model":"a","local":{}}}""", "Reject unknown provider");
        Reject("""{"azureFoundry":{"model":"a","local":{}}}""", "Reject local Foundry");
        Reject("""{"azureFoundry":{"model":"a","api":{"keyEnv":"KEY"}}}""", "Require Foundry endpoint");
        Reject("""{"openai":{"model":"a","api":{}}}""", "Require API key variable");
        Reject("""{"gemini":{"model":"a","local":{"enabld":false}}}""", "Reject misspelled setting");
        Reject("""{"gemini":{"model":"a","enabled":false,"local":{}}}""", "Reject removed provider enabled setting");
        Reject("""{"gemini":{"model":"a","local":{"enabled":true}}}""", "Reject removed local enabled setting");
        Reject("""{"gemini":{"model":"a","api":{"keyEnv":"KEY","enabled":false}}}""", "Reject removed API enabled setting");
        Reject("""{"routes":[{"id":"old","provider":"openai","mode":"local","model":"a","effort":"low","funding":"included"}]}""",
            "Reject route arrays");
        Reject("""{"gemini":{"model":"a","local":{}},"routes":[]}""", "Reject route arrays alongside providers");
        Reject("""{"routing":"random","gemini":{"model":"a","local":{}}}""", "Reject removed routing strategies");
        Reject("""{"gemini":{"model":"a","local":{"order":1}}}""", "Reject removed numeric priorities");
        Reject("""{"gemini":{"model":"a","local":{"funding":"free"}}}""", "Reject removed funding setting");
        Reject("""{"gemini":{"model":"a","effort":"high; rm","local":{}}}""", "Reject effort that is not a plain word");

        File.WriteAllText(path, """
            {
              "gemini": { "model": "a", "local": {} },
              "openai": { "model": "b", "api": { "keyEnv": "KEY" } },
              "grok": { "model": "c", "local": {} }
            }
            """);
        var ordered = new HerrickAI(Settings.Load(path));
        ordered.CanUse = _ => false;
        try { await ordered.QueryAsync("order"); throw new Exception("Expected skips"); }
        catch (UnavailableException e)
        {
            Check(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-local", "openai-api", "grok-local"]),
                "Top-to-bottom JSON order applies across CLI and API connections");
        }

        File.WriteAllText(path, """
            {
              "grok": { "model": "a", "local": {}, "api": { "keyEnv": "KEY", "metered": false } },
              "gemini": { "model": "b", "api": { "keyEnv": "KEY", "metered": false }, "local": {} }
            }
            """);
        var modes = new HerrickAI(Settings.Load(path));
        modes.CanUse = _ => false;
        try { await modes.QueryAsync("modes"); throw new Exception("Expected skips"); }
        catch (UnavailableException e)
        {
            Check(e.Attempts.Select(a => a.Id).SequenceEqual(["grok-local", "grok-api", "gemini-api", "gemini-local"]),
                "Moving providers and modes in JSON changes their attempt sequence");
        }
    }

    static async Task CheckApiToCli(string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            openai = Api(),
            gemini = Cli()
        }));
        var stub = new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        using var http = new HttpClient(stub);
        var client = new HerrickAI(Settings.Load(path), http);
        var first = await client.QueryAsync("hello");
        var second = await client.QueryAsync("hello again");
        Check(first.Text == "ok" && first.Attempts is
            [{ Id: "openai-api", Status: "HTTP 429" }, { Id: "gemini-local", Status: "ok" }] &&
            second.Attempts[0] is { Status: "HTTP 429", Skipped: true } && second.Provider == "gemini" && stub.Calls == 1,
            "One config and client handle API limits, local fallback and cooldown");
    }

    public static async Task<int> Run()
    {
        var folder = Directory.CreateTempSubdirectory();
        var env = new[] { Key, Url, Fixture }.ToDictionary(x => x, Environment.GetEnvironmentVariable);
        try
        {
            _ = new HerrickAI();
            Check(true, "Load the sample config");
            await CheckConfiguration(Path.Combine(folder.FullName, "ai.json"));
            Environment.SetEnvironmentVariable(Key, "offline");
            Environment.SetEnvironmentVariable(Url, "https://stub.invalid/openai/v1/");
            Environment.SetEnvironmentVariable(Fixture, "offline-test");
            await CheckApiToCli(Path.Combine(folder.FullName, "ai.json"));
            await CheckExtensions(folder.FullName);
            var image = Path.Combine(folder.FullName, "photo 1.png");
            await File.WriteAllBytesAsync(image, [1, 2, 3]);
            var clock = new Clock();
            int first = 0;
            var stub = new Stub((req, body) =>
            {
                if (req.Headers.Authorization?.ToString() != "Bearer offline" ||
                    req.RequestUri!.AbsolutePath != "/v1/responses" ||
                    (string?)JsonNode.Parse(body)?["reasoning"]?["effort"] != "low")
                    throw new Exception("Invalid Responses request");
                if (req.RequestUri.Host == "api.openai.com" && ++first == 1)
                {
                    var res = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    res.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                    res.Headers.Add("x-ratelimit-remaining-requests", "0");
                    return res;
                }
                return Ok(Good);
            });
            using var http = new HttpClient(stub);
            var ai = new HerrickAI(new()
            {
                OpenAI = Api(), Grok = Api()
            }, http) { Clock = clock };
            var log = new List<Attempt>();
            ai.OnAttempt = log.Add;
            var a = await ai.QueryAsync("one");
            Check(a.Provider == "grok" && a.Model == "reported" && a.Text == "hello" && stub.Calls == 2,
                "Configured API order, next connection on 429, first success wins");
            Check(log.Count == 2 && log[0].Limits?[0] is { Name: "requests", Remaining: 0, Unit: LimitUnit.Requests } &&
                a.Usage?.InputTokens == 10 && a.Limits == null, "Logs, token counts and unknown limits");
            Check((await ai.QueryAsync("two")).Attempts[0] is { Status: "HTTP 429", Skipped: true } && first == 1,
                "Skip until Retry-After");
            clock.Time = clock.Time.AddSeconds(31);
            Check((await ai.QueryAsync("three")).Provider == "openai" && first == 2, "Restored priority after reset");
            ai.OnAttempt = _ => throw new IOException();
            Check((await ai.QueryAsync("four")).Provider == "openai" && first == 3, "Logger failure cannot trigger another call");
            var filtered = new HerrickAI(new()
            {
                OpenAI = Api(metered: true), Claude = Api(metered: true), Grok = Api()
            }, http);
            filtered.CanUse = _ => false;
            var before = stub.Calls;
            try { await filtered.QueryAsync("x"); throw new Exception("expected failure"); }
            catch (UnavailableException e) { Check(e.Attempts.Count == 3 && stub.Calls == before, "Billing gate, preflight and aggregate failure"); }
            var snapshot = await new HerrickAI(new()
            {
                OpenAI = Api(metered: true), Grok = new("m", Api: new("HERRICK_AI_UNSET_KEY", Metered: false)),
                Ollama = new("local-model", Local: new())
            }, http).GetAvailabilityAsync(refresh: true);
            Check(snapshot.Select(a => $"{a.Route.Id}:{a.Status}").SequenceEqual(
                    ["openai-api:billing disabled", "grok-api:key unavailable", "ollama-local:available"]) && stub.Calls == before,
                "Availability lists every connection in order without sending a prompt");
            try { await ai.QueryAsync("x", new CancellationToken(true)); throw new Exception("expected cancellation"); }
            catch (OperationCanceledException) { Check(stub.Calls == before, "Caller cancellation stops all routes"); }

            var probe = new Stub((req, content) =>
            {
                var json = JsonNode.Parse(content)!;
                if (!content.Contains("AQID") || !content.Contains("color")) throw new Exception("Missing image or prompt");
                switch (req.RequestUri!.Host)
                {
                    case "api.anthropic.com":
                        Check(req.Headers.Contains("x-api-key") && (string?)json["output_config"]?["effort"] == "low", "Claude API request");
                        return new(HttpStatusCode.ServiceUnavailable);
                    case "generativelanguage.googleapis.com":
                        Check(req.Headers.Contains("x-goog-api-key") && (string?)json["generationConfig"]?["thinkingConfig"]?["thinkingLevel"] == "LOW", "Gemini API request");
                        return new(HttpStatusCode.ServiceUnavailable);
                    case "stub.invalid":
                        Check(req.Headers.Contains("api-key") && (string?)json["reasoning_effort"] == "low", "Foundry API request");
                        return Ok("""{"choices":[{"finish_reason":"stop","message":{"content":"{\"color\":\"red\"}"}}],"usage":{"prompt_tokens":12,"completion_tokens":4}}""");
                    default: throw new Exception("Wrong endpoint");
                }
            });
            using var testHttp = new HttpClient(probe);
            var vision = new HerrickAI(new() { Claude = Api(), Gemini = Api(), AzureFoundry = Api(endpoint: Url) }, testHttp);
            var house = await vision.QueryAsync("color?", [image]);
            Check(house.Text == "{\"color\":\"red\"}" && house.Provider == "azureFoundry" &&
                house.Attempts[0].Status == "HTTP 503" && house.Attempts[1].Status == "HTTP 503",
                "Multimodal requests fail over to the next configured provider");
            Check(house.Usage is { InputTokens: 12, OutputTokens: 4 }, "Winning provider reports tokens");
            var local = new HerrickAI(new() { OpenAI = Cli() }, testHttp);
            var codex = await local.QueryAsync("color?", [image]);
            Check(codex.Text.Contains("blue") && codex.Usage?.OutputTokens == 2,
                "Fresh Codex CLI invocation handles images and reports tokens");
            var overrides = new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
                "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY" };
            foreach (var key in overrides)
            {
                env[key] = Environment.GetEnvironmentVariable(key);
                Environment.SetEnvironmentVariable(key, null);
            }
            var claude = await new HerrickAI(new() { Claude = Cli() }, testHttp).QueryAsync("hello");
            Check(claude.Text == "ok" && claude.Usage?.OutputTokens == 5 &&
                claude.Limits?[0] is { Name: "five hour", Remaining: 75, Unit: LimitUnit.Percent },
                "ClaudeCode.Cli simulated plan window and usage");
            var typedClaude = await new HerrickAI(new() { Claude = Cli() }).QueryAsync<House>("Describe a blue house.");
            Check(typedClaude.Data.Color == "blue", "Claude Code receives the generated typed schema");
            foreach (var settings in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
            {
                var item = await new HerrickAI(settings, testHttp).QueryAsync("hello");
                Check(item.Text == "ok", item.Provider + " simulated text CLI");
            }
            Console.WriteLine($"{passed} checks passed. No provider calls were made.");
            return 0;
        }
        finally
        {
            foreach (var pair in env) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            folder.Delete(true);
        }
    }

    public static async Task<int> FakeCli(string[] args)
    {
        if (args.Length == 0) return 3;
        if (args.Contains("acp") || args.Contains("agent") && args.Contains("stdio")) return await FakeAcp(args);
        if (args is ["app-server", "--listen", "stdio://"])
        {
            var init = JsonNode.Parse((await Console.In.ReadLineAsync())!);
            if ((string?)init?["method"] != "initialize") return 11;
            Console.WriteLine("""{"id":1,"result":{}}""");
            if ((string?)JsonNode.Parse((await Console.In.ReadLineAsync())!)?["method"] != "initialized") return 12;
            if ((string?)JsonNode.Parse((await Console.In.ReadLineAsync())!)?["method"] != "account/rateLimits/read") return 13;
            if (Environment.GetEnvironmentVariable("HERRICK_AI_QUOTA_TEST") == "unavailable")
            {
                Console.WriteLine("""{"id":2,"error":{"code":-32000,"message":"quota unavailable"}}""");
                await Console.In.ReadToEndAsync();
                return 0;
            }
            Console.WriteLine("""{"method":"account/rateLimits/updated","params":{}}""");
            var exhausted = Environment.GetEnvironmentVariable("HERRICK_AI_QUOTA_TEST") == "exhausted";
            var credits = Environment.GetEnvironmentVariable("HERRICK_AI_QUOTA_TEST") == "credits";
            Console.WriteLine(JsonSerializer.Serialize(new { id = 2, result = new
            {
                rateLimits = new { limitId = "codex", planType = "plus",
                    primary = new { usedPercent = exhausted || credits ? 100 : 25, windowDurationMins = 300, resetsAt = 2000000000 },
                    secondary = new { usedPercent = exhausted ? 100 : 1, windowDurationMins = 10080, resetsAt = 2000100000 },
                    credits = new { hasCredits = credits, unlimited = false, balance = credits ? "10" : "0" } },
                rateLimitResetCredits = new { availableCount = 2 }
            } }));
            await Console.In.ReadToEndAsync();
            return 0;
        }
        if (args is ["server", "status", "-o", "json"])
        {
            Console.WriteLine("""{"running":true,"webUrls":["http://127.0.0.1:54321"]}""");
            return 0;
        }
        if (args is ["model", "list", "--loaded", "-o", "json"])
        {
            Console.WriteLine("""{"models":[{"id":"embed","type":"Embedding"},{"id":"local-phi","type":"Chat"}]}""");
            return 0;
        }
        if (args[0] == "usage")
        {
            if (Environment.GetEnvironmentVariable("HERRICK_AI_USAGE_TRACE") is { Length: > 0 } trace)
                await File.AppendAllTextAsync(trace, "usage\n");
            var scenario = Environment.GetEnvironmentVariable("HERRICK_AI_LIMIT_TEST");
            if (scenario == "unavailable") return 14;
            var exhausted = scenario is "exhausted" or "overage";
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                usedPercent = exhausted ? 100 : 25, resetsAt = "2033-05-18T03:33:20Z",
                payAsYouGo = new { mode = scenario == "overage" ? "enabled" : "disabled" },
                command = new { data = new { groups = new[]
                {
                    new { name = "Gemini", buckets = new[]
                    {
                        new { name = "Weekly Limit Remaining", remaining_fraction = exhausted ? 0 : 0.8,
                            reset_time = "2033-05-18T03:33:20Z" }
                    } }
                } } }
            }));
            return 0;
        }
        if (args[0] == "login") { Console.Error.WriteLine("Logged in using ChatGPT"); return 0; }
        if (args.Any(a => a is "--continue" or "--resume" or "resume" or "--conversation" or "--session-id" or "-r"))
            return 7;
        if (!args.Contains("test-model") || !args.Any(a => a.Contains("low"))) return 4;
        var input = await Console.In.ReadToEndAsync();
        if (Environment.GetEnvironmentVariable("HERRICK_AI_PROMPT_TRACE") is { Length: > 0 } promptTrace)
        {
            var systemFile = args.SkipWhile(a => a != "--system-prompt-file").Skip(1).FirstOrDefault();
            var system = systemFile != null && File.Exists(systemFile) ? await File.ReadAllTextAsync(systemFile) : null;
            await File.AppendAllTextAsync(promptTrace, JsonSerializer.Serialize(new { args, input, system }) + Environment.NewLine);
        }
        var typed = args.Contains("--json-schema") || args.Contains("--output-schema");
        if (typed)
        {
            var index = Array.IndexOf(args, args.Contains("--json-schema") ? "--json-schema" : "--output-schema");
            var schema = args.Contains("--output-schema") ? await File.ReadAllTextAsync(args[index + 1]) : args[index + 1];
            if (JsonNode.Parse(schema)?["properties"]?["color"] == null) return 15;
        }
        var answer = typed ? "{\"color\":\"blue\"}" : "ok";
        if (args.Contains("--safe-mode"))
        {
            if (!args.Contains("--no-session-persistence")) return 8;
            Console.WriteLine("""{"type":"system","subtype":"init","model":"test-model"}""");
            Console.WriteLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{"five_hour":{"utilization":0.25,"resetsAt":2000000000}}}}""");
            Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = answer, structured_output = typed ? new { color = "blue" } : null, usage = new { input_tokens = 4, output_tokens = 5, cache_creation_input_tokens = 0, cache_read_input_tokens = 0 }, total_cost_usd = 0.001, duration_ms = 10 }));
        }
        else if (args[0] == "exec")
        {
            if (!args.Contains("--ephemeral") || !args.Contains("features.memories=false")) return 9;
            if (!input.Contains("color?") || !args.Contains("--image")) return 5;
            await File.WriteAllTextAsync(args[Array.IndexOf(args,"--output-last-message")+1], """{"color":"blue"}""");
            Console.WriteLine("""{"type":"turn.completed","usage":{"output_tokens":2}}""");
        }
        else if (args.Contains("--prompt-file"))
        {
            if (!args.Contains("--no-memory")) return 10;
            Console.WriteLine(JsonSerializer.Serialize(new { type = "result", result = answer, usage = new { input_tokens = 10, output_tokens = 5, reasoning_tokens = 2 } }));
        }
        else
        {
            if (args.Contains("plan") || !args.Contains("--disable-slash-commands") || !args.Contains("--settings"))
                return 6;
            Console.WriteLine(JsonSerializer.Serialize(new { @event = "result", result = new { response = answer, usage = new { input_tokens = 9, output_tokens = 6, thinking_tokens = 3 } } }));
        }
        return 0;
    }
}
