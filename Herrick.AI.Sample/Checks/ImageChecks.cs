using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI;

static partial class Checks
{
    static async Task<int> FakeAcp(string[] args)
    {
        async Task<JsonNode> Read(string method)
        {
            var message = JsonNode.Parse((await Console.In.ReadLineAsync())!)!;
            if (message["method"]?.ToString() != method) throw new Exception("Unexpected ACP method");
            return message;
        }
        void Reply(JsonNode message, object result) =>
            Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = message["id"], result }));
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
        var permission = JsonNode.Parse((await Console.In.ReadLineAsync())!);
        if (permission?["result"]?["outcome"]?["outcome"]?.ToString() != "cancelled") return 19;
        var staged = Path.Combine(Environment.CurrentDirectory, "staged.png");
        await File.WriteAllBytesAsync(staged, Convert.FromBase64String(images[0]!["data"]!.ToString()));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 91, method = "session/request_permission", @params = new
            {
                toolCall = new { kind = "read", rawInput = new { target_file = staged } },
                options = new[] { new { kind = "allow_once", optionId = "read-image" } }
            }
        }));
        permission = JsonNode.Parse((await Console.In.ReadLineAsync())!);
        if (permission?["result"]?["outcome"]?["optionId"]?.ToString() != "read-image") return 20;
        await File.WriteAllBytesAsync(staged, [9, 8, 7]);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 92, method = "session/request_permission", @params = new
            {
                toolCall = new { kind = "read", rawInput = new { target_file = staged } },
                options = new[] { new { kind = "allow_once", optionId = "unrelated-file" } }
            }
        }));
        permission = JsonNode.Parse((await Console.In.ReadLineAsync())!);
        if (permission?["result"]?["outcome"]?["outcome"]?.ToString() != "cancelled") return 21;
        Console.WriteLine("""{"method":"session/update","params":{"update":{"sessionUpdate":"usage_update","used":99999}}}""");
        Console.WriteLine("""{"method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"{\"color\":"}}}}""");
        Console.WriteLine("""{"method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"\"blue\"}"}}}}""");
        Reply(prompt, new { stopReason = scenario == "incomplete" ? "max_tokens" : "end_turn",
            usage = new { inputTokens = 12, outputTokens = 3 } });
        await Console.In.ReadToEndAsync();
        return 0;
    }

    static async Task CheckCliImages(string folder)
    {
        var names = new[] { "HERRICK_AI_ACP_TEST", "HERRICK_AI_ACP_TRACE", Trace };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        var png = Path.Combine(folder, "large.png");
        var jpg = Path.Combine(folder, "second.jpg");
        await File.WriteAllBytesAsync(png, new byte[40000]);
        await File.WriteAllBytesAsync(jpg, [1, 2, 3]);
        try
        {
            Environment.SetEnvironmentVariable(names[0], null);
            foreach (var name in new[] { "gemini", "grok" })
            {
                var trace = Path.Combine(folder, name + "-acp.txt");
                Environment.SetEnvironmentVariable(names[1], trace);
                var settings = name == "gemini" ? new Settings { Gemini = Cli() } : new Settings { Grok = Cli() };
                var client = new HerrickAI(settings);
                var plain = await client.QueryAsync("Look at these images.", [png, jpg]);
                var typed = await client.QueryAsync<House>("Describe their color.", [png, jpg]);
                var prompts = Path.Combine(folder, name + "-prompts.txt");
                Environment.SetEnvironmentVariable(names[2], prompts);
                var labelled = await client.QueryAsync(new Prompt("Look at", Part.Image(png), "and", Part.Image(jpg))
                {
                    Instructions = "Be brief."
                });
                Environment.SetEnvironmentVariable(names[2], null);
                var sent = JsonNode.Parse(File.ReadAllLines(prompts)[^1])!.AsArray()
                    .Select(p => (string?)p?["text"] ?? (string?)p?["mimeType"]);
                var sessions = File.ReadAllLines(trace);
                Check(plain.Text.Contains("blue") && typed.Data.Color == "blue" &&
                    typed.Usage is { InputTokens: 12, OutputTokens: 3 } &&
                    sessions.Length == 3 && sessions.Distinct().Count() == 3,
                    name + " sends images over stdin with fresh sessions, attachment-only reads, typed output and usage");
                Check(labelled.Text.Contains("blue") &&
                    string.Join("|", sent) == "Be brief.|Look at|image/png|and|image/jpeg",
                    name + " gets instructions first, then text and images in order, over ACP");
            }
            Environment.SetEnvironmentVariable(names[1], null);
            using var http = new HttpClient(new Stub((_, _) => Ok(
                """{"done":true,"message":{"content":"fallback"}}""")));
            foreach (var scenario in new[] { "unsupported", "incomplete" })
            {
                Environment.SetEnvironmentVariable(names[0], scenario);
                var result = await new HerrickAI(new()
                {
                    Gemini = Cli(), Ollama = new("local-model", Local: new())
                }, http).QueryAsync("Look at these images.", [png, jpg]);
                Check(result.Provider == "ollama" && result.Attempts.Count == 2 &&
                    result.Attempts[0].Status == (scenario == "unsupported" ? "CLI image input unavailable" : "Incomplete ACP response"),
                    "Unavailable or incomplete CLI image responses fall back");
                if (scenario == "incomplete")
                    Check(result.Attempts[0].Usage?.InputTokens == 12, "Failed ACP responses retain reported token usage");
            }
            Environment.SetEnvironmentVariable(names[0], "wait");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await new HerrickAI(new() { Gemini = Cli(), FetchQuota = false })
                    .QueryAsync("Look at these images.", [png, jpg], cancel.Token);
                throw new Exception("Expected cancelled image request");
            }
            catch (OperationCanceledException)
            {
                Check(timer.Elapsed < TimeSpan.FromSeconds(5), "Cancelling an ACP image request stops its process promptly");
            }
        }
        finally { foreach (var pair in saved) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }
}
