using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>
/// Copies of the test program stand in for each CLI the SDK runs: codex, claude, gemini, grok, copilot and foundry. The
/// tests set <see cref="Fixture"/> for the processes they start, so those copies act as a CLI. Each checks the
/// arguments and input it gets, as the real CLI's options require, and answers as that CLI would.
/// </summary>
static class FakeCli
{
    public const string Fixture = "HERRICK_AI_FIXTURE";
    public const string On = "offline-test";
    /// <summary>When set to a file, each run writes down its arguments and the sign-in folders it was given.</summary>
    public const string HomeTrace = "HERRICK_AI_HOME_TRACE";

    /// <summary>The test program, which the tests set as each connection's CLI.</summary>
    public static readonly string Exe = Path.Combine(AppContext.BaseDirectory,
        "Herrick.AI.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    /// <summary>The folder VS Code keeps its own copilot in, which only starts the CLI.</summary>
    public const string Shim = "copilot-shim";

    /// <summary>Copies the test program, with all it needs, to stand in for a CLI that's found by its folder and name.</summary>
    public static void CopyTo(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
            File.Copy(file, Path.Combine(folder, file == Exe ? name : Path.GetFileName(file)));
    }

    /// <summary>Answers as the CLI its arguments belong to. A nonzero exit code means an argument was wrong.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0) return 3;
        // VS Code's own copilot, with no CLI to start.
        if (new DirectoryInfo(AppContext.BaseDirectory).Name == Shim) return 127;
        if (Environment.GetEnvironmentVariable(HomeTrace) is { Length: > 0 } homes)
            await File.AppendAllTextAsync(homes, JsonSerializer.Serialize(new
            {
                args = string.Join(' ', args), claude = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
                codex = Environment.GetEnvironmentVariable("CODEX_HOME"), grok = Environment.GetEnvironmentVariable("GROK_HOME")
            }) + "\n");
        if (args.Contains("--acp")) return await CopilotAsync(args);
        if (args.Contains("--headless")) return await CopilotQuotaAsync(args);
        if (args.Contains("acp") || args.Contains("agent") && args.Contains("stdio")) return await AcpAsync(args);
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
                rateLimitResetCredits = new { availableCount = 2, credits = new[]
                {
                    new { status = "redeemed", expiresAt = 1900000000 }, new { status = "available", expiresAt = 2000300000 },
                    new { status = "available", expiresAt = 2000200000 }
                } }
            } }));
            await Console.In.ReadToEndAsync();
            return 0;
        }
        if (args is ["server", "status", "-o", "json"])
        {
            Console.WriteLine("""{"running":true,"webUrls":["http://127.0.0.1:54321"]}""");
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
                        new { name = "Weekly Limit Remaining", window = "weekly", remaining_fraction = exhausted ? 0 : 0.8,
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
            Console.WriteLine("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{"five_hour":{"utilization":0.25,"resetsAt":2000000000},"seven_day_opus":{"utilization":0.021,"resetsAt":2000100000}}}}""");
            // Asked for its answer as it's written, Claude Code prints each piece, with its thinking beside them.
            if (args.Contains("--include-partial-messages"))
            {
                if (typed) return 16;
                Console.WriteLine("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Say it."}}}""");
                Console.WriteLine("""{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"o"}}}""");
                Console.WriteLine("""{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"k"}}}""");
            }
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

    /// <summary>
    /// Copilot is started in a home of its own inside its scratch folder, holding a copy of the sign-in unless it's the
    /// GitHub CLI's, with memories and plugins off. Nonzero when it isn't.
    /// </summary>
    static int CopilotHome()
    {
        var home = Environment.GetEnvironmentVariable("COPILOT_HOME");
        if (home == null || !home.StartsWith(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase)) return 22;
        var config = Path.Combine(home, "config.json");
        var signedIn = File.Exists(config) ? File.ReadAllText(config).Contains("loggedInUsers")
            : File.Exists(Path.Combine(Environment.GetEnvironmentVariable("GH_CONFIG_DIR") ?? "", "hosts.yml"));
        if (!signedIn) return 23;
        if (File.ReadAllText(Path.Combine(home, "settings.json")) != """{"memory":false}""" ||
            Environment.GetEnvironmentVariable("COPILOT_PLUGIN_DIR_ONLY") != "true" ||
            Environment.GetEnvironmentVariable("COPILOT_AUTO_UPDATE") != "false") return 24;
        return 0;
    }

    // The next ACP request, which must be this one.
    static async Task<JsonNode> Read(string method)
    {
        var request = JsonNode.Parse((await Console.In.ReadLineAsync())!)!;
        return request["method"]?.ToString() == method ? request : throw new Exception("Unexpected ACP method");
    }

    static void Reply(JsonNode request, object result) =>
        Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = request["id"], result }));

    /// <summary>Copilot over ACP, with no tools: its answer arrives in pieces, with its thinking beside them.</summary>
    static async Task<int> CopilotAsync(string[] args)
    {
        if (CopilotHome() is not 0 and var wrong) return wrong;
        if (!args.Contains("--stdio") || !args.Contains("--available-tools=") || !args.Contains("--no-custom-instructions"))
            return 25;
        static void Update(object update) =>
            Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "session/update", @params = new { update } }));
        Reply(await Read("initialize"), new { agentCapabilities = new { promptCapabilities = new { image = true } } });
        Reply(await Read("session/new"), new { sessionId = "s1", configOptions = new[]
            { new { id = "reasoning_effort", category = "thought_level" } } });
        var model = await Read("session/set_model");
        if (model["params"]?["modelId"]?.ToString() != "test-model") return 26;
        Reply(model, new { });
        var effort = await Read("session/set_config_option");
        if (effort["params"]?["configId"]?.ToString() != "reasoning_effort" || effort["params"]?["value"]?.ToString() != "low")
            return 27;
        Reply(effort, new { });
        var prompt = await Read("session/prompt");
        Update(new { sessionUpdate = "agent_thought_chunk", content = new { type = "text", text = "Thinking it over." } });
        Update(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "Hel" } });
        Update(new { sessionUpdate = "usage_update", used = 4000, size = 872000 });
        Update(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "lo" } });
        Reply(prompt, new { stopReason = "end_turn", usage = new { inputTokens = 12, outputTokens = 3, thoughtTokens = 2,
            cachedReadTokens = 1 } });
        await Console.In.ReadToEndAsync();
        return 0;
    }

    /// <summary>Copilot's headless server answering account.getQuota, in framed JSON-RPC, after a notification.</summary>
    static async Task<int> CopilotQuotaAsync(string[] args)
    {
        if (CopilotHome() is not 0 and var wrong) return wrong;
        if (!args.Contains("--stdio")) return 28;
        var input = Console.OpenStandardInput();
        var length = 0;
        var line = new StringBuilder();
        for (var one = new byte[1]; await input.ReadAsync(one) == 1;)
        {
            if (one[0] == '\r') continue;
            if (one[0] != '\n') { line.Append((char)one[0]); continue; }
            if (line.Length == 0) break;
            length = int.Parse(line.ToString().Split(':')[1]);
            line.Clear();
        }
        var request = new byte[length];
        await input.ReadExactlyAsync(request);
        if ((string?)JsonNode.Parse(request)?["method"] != "account.getQuota") return 29;
        var exhausted = Environment.GetEnvironmentVariable("HERRICK_AI_COPILOT_TEST") == "exhausted";
        var output = Console.OpenStandardOutput();
        foreach (var message in new object[]
        {
            new { jsonrpc = "2.0", method = "session.lifecycle", @params = new { } },
            new { jsonrpc = "2.0", id = 1, result = new { quotaSnapshots = new
            {
                chat = new { isUnlimitedEntitlement = true, remainingPercentage = 100 },
                premium_interactions = new { isUnlimitedEntitlement = false, entitlementRequests = 40000,
                    usedRequests = exhausted ? 40000 : 22920, remainingPercentage = exhausted ? 0 : 42.7,
                    overage = exhausted ? 250 : 0, overageAllowedWithExhaustedQuota = true, tokenBasedBilling = true,
                    resetDate = "2027-01-01T00:00:00.000Z" }
            } } }
        })
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(message);
            await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            await output.WriteAsync(body);
        }
        await output.FlushAsync();
        await input.CopyToAsync(Stream.Null);
        return 0;
    }

    /// <summary>A Gemini or Grok agent over ACP, which is how they read images.</summary>
    static async Task<int> AcpAsync(string[] args)
    {
        var init = await Read("initialize");
        var scenario = Environment.GetEnvironmentVariable("HERRICK_AI_ACP_TEST");
        Reply(init, new { agentCapabilities = new { promptCapabilities = new { image = scenario != "unsupported" } } });
        if (scenario == "unsupported") { await Console.In.ReadToEndAsync(); return 0; }
        var session = await Read("session/new");
        var sessionId = Guid.NewGuid().ToString();
        if (Environment.GetEnvironmentVariable("HERRICK_AI_ACP_TRACE") is { } trace)
            await File.AppendAllTextAsync(trace, sessionId + "\n");
        Reply(session, new { sessionId, configOptions = new[]
        {
            new { id = "thinking", category = "thought_level" }
        } });
        var model = await Read("session/set_model");
        if (model["params"]?["modelId"]?.ToString() != "test-model") return 16;
        Reply(model, new { });
        if (args.Contains("acp"))
        {
            var effort = await Read("session/set_config_option");
            if (effort["params"]?["value"]?.ToString() != "low") return 17;
            Reply(effort, new { });
        }
        var prompt = await Read("session/prompt");
        if (scenario == "wait") await Task.Delay(10000);
        var parts = (JsonArray)prompt["params"]!["prompt"]!;
        if (Environment.GetEnvironmentVariable("HERRICK_AI_PROMPT_TRACE") is { Length: > 0 } promptTrace)
            await File.AppendAllTextAsync(promptTrace, parts.ToJsonString() + Environment.NewLine);
        var images = parts.Where(p => p?["type"]?.ToString() == "image").ToArray();
        if (images.Length != 2 || images[0]!["mimeType"]!.ToString() != "image/png" ||
            images[1]!["mimeType"]!.ToString() != "image/jpeg" ||
            Convert.FromBase64String(images[0]!["data"]!.ToString()).Length != 40000)
            return 18;
        Console.WriteLine("""{"jsonrpc":"2.0","id":90,"method":"session/request_permission","params":{}}""");
        static async Task<JsonNode?> Permission() =>
            JsonNode.Parse((await Console.In.ReadLineAsync())!)?["result"]?["outcome"];
        if ((await Permission())?["outcome"]?.ToString() != "cancelled") return 19;
        var staged = Path.Combine(Environment.CurrentDirectory, "staged.png");
        void AskToRead(int id, string optionId) => Console.WriteLine(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id, method = "session/request_permission", @params = new
            {
                toolCall = new { kind = "read", rawInput = new { target_file = staged } },
                options = new[] { new { kind = "allow_once", optionId } }
            }
        }));
        await File.WriteAllBytesAsync(staged, Convert.FromBase64String(images[0]!["data"]!.ToString()));
        AskToRead(91, "read-image");
        if ((await Permission())?["optionId"]?.ToString() != "read-image") return 20;
        await File.WriteAllBytesAsync(staged, [9, 8, 7]);
        AskToRead(92, "unrelated-file");
        if ((await Permission())?["outcome"]?.ToString() != "cancelled") return 21;
        Console.WriteLine("""{"method":"session/update","params":{"update":{"sessionUpdate":"usage_update","used":99999}}}""");
        Console.WriteLine("""{"method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{\"color\":"}}}}""");
        Console.WriteLine("""{"method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"\"blue\"}"}}}}""");
        Reply(prompt, new { stopReason = scenario == "incomplete" ? "max_tokens" : "end_turn",
            usage = new { inputTokens = 12, outputTokens = 3 } });
        await Console.In.ReadToEndAsync();
        return 0;
    }
}
