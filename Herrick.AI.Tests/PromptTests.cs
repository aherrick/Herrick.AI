using System.Net;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>A Prompt carries text and images in order, instructions, and a schema you write.</summary>
public class PromptTests : OfflineTest
{
    const string Built = """{"type":"object","additionalProperties":false,"required":["year"],"properties":{"year":{"type":"integer","minimum":1800}}}""";

    async Task<(string Png, string Jpg)> Images()
    {
        var png = Path.Combine(Folder, "order.png");
        var jpg = Path.Combine(Folder, "order.jpg");
        await File.WriteAllBytesAsync(png, [1, 2, 3]);
        await File.WriteAllBytesAsync(jpg, [4, 5, 6]);
        return (png, jpg);
    }

    [Fact]
    public async Task ApisGetPartsInOrderAndInstructionsAsTheSystemPrompt()
    {
        var (png, jpg) = await Images();
        var prompt = new Prompt("Which is older?", "First:", Part.Image(png), "Second:", Part.Image(jpg))
        {
            Instructions = "You date houses."
        };
        const string Order = "Which is older?|First:|image/png|Second:|image/jpeg";
        var bodies = new Dictionary<string, JsonNode>();
        var stub = new Stub((req, body) =>
        {
            bodies[req.RequestUri!.Host] = JsonNode.Parse(body)!;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(stub);
        var apis = new HerrickAI(new() { OpenAI = Api(), Claude = Api(), Gemini = Api(), AzureFoundry = Api(endpoint: Var(Url)) }, http);
        await Assert.ThrowsAnyAsync<UnavailableException>(() => apis.QueryAsync(prompt));
        static string Mime(string? url) => url?.Split(';')[0].Replace("data:", "") ?? "";
        static string Join(JsonNode? parts, Func<JsonNode, string?> read) =>
            string.Join("|", parts!.AsArray().Select(p => read(p!)));
        var openai = bodies["api.openai.com"];
        var claude = bodies["api.anthropic.com"];
        var gemini = bodies["generativelanguage.googleapis.com"];
        var foundry = bodies["stub.invalid"]["messages"]!.AsArray();
        var (system, user) = (foundry[0]!, foundry[^1]!);
        Assert.True((string?)openai["instructions"] == "You date houses." &&
            Join(openai["input"]![0]!["content"], p => (string?)p["type"] == "input_image" ? Mime((string?)p["image_url"]) : (string?)p["text"]) == Order &&
            (string?)claude["system"]?[0]?["text"] == "You date houses." &&
            (string?)claude["system"]?[0]?["cache_control"]?["type"] == "ephemeral" &&
            Join(claude["messages"]![0]!["content"], p => (string?)p["source"]?["media_type"] ?? (string?)p["text"]) == Order &&
            (string?)gemini["systemInstruction"]?["parts"]?[0]?["text"] == "You date houses." &&
            Join(gemini["contents"]![0]!["parts"], p => (string?)p["inlineData"]?["mimeType"] ?? (string?)p["text"]) == Order &&
            foundry.Count == 2 && (string?)system["role"] == "system" &&
            (string?)system["content"] == "You date houses." &&
            Join(user["content"], p => p["image_url"] is { } image ? Mime((string?)image["url"]) : (string?)p["text"]) == Order,
            "APIs get text and images in the prompt's order, and its instructions as the system prompt");
    }

    [Fact]
    public async Task ClaudeAsksForAllItsModelCanWriteInItsWorkspace()
    {
        var sent = new List<(string Path, string? Workspace, JsonNode? Body)>();
        var stub = new Stub((req, body) =>
        {
            sent.Add((req.RequestUri!.AbsolutePath,
                req.Headers.TryGetValues("anthropic-workspace-id", out var ids) ? ids.Single() : null,
                body.Length > 0 ? JsonNode.Parse(body) : null));
            return Ok(req.Method == HttpMethod.Get
                ? """{"type":"model","max_tokens":64000}"""
                : """{"stop_reason":"end_turn","content":[{"type":"text","text":"hi"}]}""");
        }, models: false);
        using var http = new HttpClient(stub);
        var settings = new Settings { Claude = new("test-model", Api: [new(Var(Key), Workspace: "wrkspc_test")]) };
        var claude = new HerrickAI(settings, http);
        await claude.QueryAsync("one");
        await claude.QueryAsync("two");
        Assert.True(sent.Select(s => s.Path).SequenceEqual(["/v1/models/test-model", "/v1/messages", "/v1/messages"]) &&
            sent.All(s => s.Workspace == "wrkspc_test") && sent.Skip(1).All(s => (int?)s.Body?["max_tokens"] == 64000),
            "Claude asks for as much as its model can write, read once from the Models API, in the key's workspace");
    }

    [Fact]
    public async Task ClisGetInstructionsFirstOrAsTheSystemPrompt()
    {
        var (png, _) = await Images();
        var trace = Path.Combine(Folder, "prompt-trace.txt");
        try
        {
            Environment.SetEnvironmentVariable(Trace, trace);
            var labelled = new Prompt("What color?", "Front:", Part.Image(png)) { Instructions = "Answer in one word." };
            var codex = await new HerrickAI(new() { OpenAI = Cli(), FetchQuota = false }).QueryAsync(labelled);
            var codexInput = (string)JsonNode.Parse(File.ReadAllLines(trace)[^1])!["input"]!;
            var cli = await new HerrickAI(new() { Claude = Cli() })
                .QueryAsync(new Prompt("What color?") { Instructions = "Answer in one word." });
            var claudeRun = JsonNode.Parse(File.ReadAllLines(trace)[^1])!;
            Assert.True(codex.Provider == "openai" && codexInput.StartsWith("Answer in one word.") &&
                codexInput.IndexOf("Front:", StringComparison.Ordinal) < codexInput.IndexOf("[Attached image 1]", StringComparison.Ordinal) &&
                cli.Provider == "claude" && (string?)claudeRun["system"] == "Answer in one word." &&
                !((string)claudeRun["input"]!).Contains("Answer in one word."),
                "CLIs get instructions first, or as Claude Code's system prompt, and labels before their images");
        }
        finally { Environment.SetEnvironmentVariable(Trace, null); }
    }

    [Fact]
    public async Task ASchemaYouWriteIsEnforced()
    {
        var sentSchemas = new List<string?>();
        var stub = new Stub((req, body) =>
        {
            var format = JsonNode.Parse(body)!["text"]?["format"];
            sentSchemas.Add((bool?)format?["strict"] == true ? format?["schema"]?.ToJsonString() : null);
            var reply = JsonNode.Parse(Good)!;
            reply["output"]![0]!["content"]![0]!["text"] = req.RequestUri!.Host == "api.openai.com"
                ? "{\"year\": 1700}" : "```json\n{\"year\": 1925}\n```";
            return Ok(reply.ToJsonString());
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http);
        var dated = await client.QueryAsync(new Prompt("When was it built?") { Schema = Built });
        Assert.True(dated.Provider == "grok" && dated.Attempts[0].Status.StartsWith("schema mismatch: /year: ", StringComparison.Ordinal) &&
            (int?)JsonNode.Parse(dated.AsJson())?["year"] == 1925 &&
            sentSchemas.Count == 2 && sentSchemas.All(s => s == JsonNode.Parse(Built)!.ToJsonString()),
            "A schema you write is enforced, checked, and its mismatches go to the next connection");
        var calls = stub.Calls;
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.QueryAsync(new Prompt("x") { Schema = "{not json" }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.QueryAsync<House>(new Prompt("x") { Schema = Built }));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.QueryAsync(new Prompt(" ")));
        Assert.True(stub.Calls == calls, "An invalid schema, a schema with a type, or an empty prompt is refused before sending");
    }

    [Fact]
    public async Task ClaudeIsGivenASchemaAsAToolToCall()
    {
        var bodies = new List<JsonNode>();
        var stub = new Stub((_, body) =>
        {
            var sent = JsonNode.Parse(body)!;
            bodies.Add(sent);
            return Ok(sent["tools"] is null
                ? """{"stop_reason":"end_turn","content":[{"type":"text","text":"[1925, 1931]"}]}"""
                : """{"stop_reason":"tool_use","content":[{"type":"text","text":"Here it is."},{"type":"tool_use","id":"t1","name":"answer","input":{"year":1925}}]}""");
        });
        using var http = new HttpClient(stub);
        var claude = new HerrickAI(new() { Claude = Api() }, http);
        var dated = await claude.QueryAsync(new Prompt("When was it built?") { Instructions = "You date houses.", Schema = Built });
        var years = await claude.QueryAsync(new Prompt("When were they built?")
            { Schema = """{"type":"array","items":{"type":"integer"}}""" });
        var (asTool, asList) = (bodies[0], bodies[1]);
        Assert.True(dated.Provider == "claude" && (int?)JsonNode.Parse(dated.AsJson())?["year"] == 1925 &&
            (string?)asTool["tools"]?[0]?["name"] == "answer" &&
            asTool["tools"]?[0]?["input_schema"]?.ToJsonString() == JsonNode.Parse(Built)!.ToJsonString() &&
            asTool["output_config"]?["format"] == null && (string?)asTool["output_config"]?["effort"] == "low" &&
            (string?)asTool["system"]?[0]?["text"] == "You date houses.\n\nAnswer only by calling the answer tool." &&
            (string?)asTool["system"]?[0]?["cache_control"]?["type"] == "ephemeral" &&
            (string?)asTool["tool_choice"]?["type"] == "auto" &&
            (bool?)asTool["tool_choice"]?["disable_parallel_tool_use"] == true,
            "Claude gets an object schema as a tool to call once, cached with the instructions, and what it passes is the answer");
        Assert.True(JsonNode.Parse(years.AsJson())?.AsArray().Count == 2 && asList["tools"] == null &&
            asList["tool_choice"] == null &&
            (string?)asList["output_config"]?["format"]?["type"] == "json_schema" && asList["system"] == null,
            "A schema that isn't an object still goes to Claude's strict output");
    }

    [Fact]
    public async Task ClaudeCorrectsAnAnswerThatDoesntMatch()
    {
        var bodies = new List<JsonNode>();
        // The first answer gives the year in words, with a property the schema doesn't have, after a thinking block.
        // Told what's wrong, Claude gives a number.
        const string first = """[{"type":"thinking","thinking":"","signature":"abc"},{"type":"tool_use","id":"t1","name":"answer","input":{"year":"about 1925","era":"20s"}}]""";
        var stub = new Stub((_, body) =>
        {
            bodies.Add(JsonNode.Parse(body)!);
            var content = bodies.Count == 1 ? first
                : """[{"type":"tool_use","id":"t2","name":"answer","input":{"year":1925}}]""";
            return Ok($$"""{"stop_reason":"tool_use","usage":{"input_tokens":100,"cache_read_input_tokens":50,"output_tokens":10},"content":{{content}}}""");
        });
        using var http = new HttpClient(stub);
        var dated = await new HerrickAI(new() { Claude = Api() }, http)
            .QueryAsync(new Prompt("When was it built?") { Schema = Built });
        var turns = bodies[^1]["messages"]!.AsArray();
        var told = turns[^1]?["content"]?[0];
        Assert.True((int?)JsonNode.Parse(dated.AsJson())?["year"] == 1925 && dated.Attempts.Count == 1 &&
            bodies.Count == 2 && dated.Usage?.InputTokens == 300 && dated.Usage?.CachedInputTokens == 100 &&
            dated.Usage?.OutputTokens == 20,
            "An answer that doesn't match goes back to Claude, and what both answers cost is counted");
        Assert.True(turns.Count == 3 && turns[1]?["content"]?.ToJsonString() == JsonNode.Parse(first)!.ToJsonString() &&
            (string?)told?["type"] == "tool_result" && (string?)told?["tool_use_id"] == "t1" &&
            (bool?)told?["is_error"] == true && ((string?)told?["content"])?.Contains(
                "\n- /year: Value is \"string\" but should be \"integer\", not \"about 1925\"\n- /era: isn't allowed here\n") == true,
            "Claude's answer goes back as it was, thinking and all, with what's wrong with it");
    }

    [Fact]
    public async Task ClaudeGetsTwoCorrectionsAtMost()
    {
        var stub = new Stub((_, _) => Ok(
            """{"stop_reason":"tool_use","usage":{"input_tokens":100,"output_tokens":10},"content":[{"type":"tool_use","id":"t","name":"answer","input":{"year":1700}}]}"""));
        using var http = new HttpClient(stub);
        var failed = await Assert.ThrowsAnyAsync<UnavailableException>(() =>
            new HerrickAI(new() { Claude = Api() }, http).QueryAsync(new Prompt("When was it built?") { Schema = Built }));
        var attempt = failed.Attempts.Single();
        Assert.True(stub.Calls == 3 && attempt.Status.StartsWith("schema mismatch: /year: ", StringComparison.Ordinal) &&
            attempt.Status.EndsWith(", not 1700", StringComparison.Ordinal) && attempt.Usage?.InputTokens == 300 &&
            attempt.Usage?.OutputTokens == 30,
            "After two corrections the answer is a mismatch that says what's wrong, and all three answers are counted");
    }

    [Fact]
    public async Task AnApiSaysWhyItTurnedARequestDown()
    {
        var stub = new Stub((req, _) => req.RequestUri!.Host == "api.anthropic.com"
            ? new(HttpStatusCode.BadRequest) { Content = new StringContent(
                """{"type":"error","error":{"type":"invalid_request_error","message":"For 'number' type,\n properties maximum, minimum are not supported."}}""") }
            : new(HttpStatusCode.Unauthorized) { Content = new StringContent(
                """{"error":{"message":"Incorrect API key provided: sk-...abcd.","type":"invalid_request_error"}}""") });
        using var http = new HttpClient(stub);
        var failed = await Assert.ThrowsAnyAsync<UnavailableException>(() =>
            new HerrickAI(new() { Claude = Api(), OpenAI = Api() }, http).QueryAsync("hello"));
        var status = failed.Attempts.ToDictionary(a => a.Id, a => a.Status);
        Assert.True(status["claude-api"] == "HTTP 400: For 'number' type, properties maximum, minimum are not supported." &&
            status["openai-api"] == "HTTP 401",
            "A refused request says why, on one line, but a sign-in error keeps only its code");
    }

    [Fact]
    public async Task APromptCanAskForAType()
    {
        var (png, _) = await Images();
        var typed = await new HerrickAI(new() { OpenAI = Cli(), FetchQuota = false })
            .QueryAsync<House>(new Prompt("What color?", Part.Image(png)));
        Assert.True(typed.Data.Color == "blue", "A Prompt can ask for a type");
    }
}
