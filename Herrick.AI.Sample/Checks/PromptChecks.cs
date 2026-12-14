using System.Net;
using System.Text.Json.Nodes;
using Herrick.AI;
using Microsoft.Extensions.DependencyInjection;

static partial class Checks
{
    const string Trace = "HERRICK_AI_PROMPT_TRACE";

    // A Prompt carries text and images in order, instructions, and a schema you write.
    static async Task CheckPrompts(string folder)
    {
        var png = Path.Combine(folder, "order.png");
        var jpg = Path.Combine(folder, "order.jpg");
        await File.WriteAllBytesAsync(png, [1, 2, 3]);
        await File.WriteAllBytesAsync(jpg, [4, 5, 6]);
        var prompt = new Prompt("Which is older?", "First:", Part.Image(png), "Second:", Part.Image(jpg))
        {
            Instructions = "You date houses."
        };
        const string Order = "Which is older?|First:|image/png|Second:|image/jpeg";

        // Every API gets the parts in order, and the instructions as its system prompt.
        var bodies = new Dictionary<string, JsonNode>();
        var apiStub = new Stub((req, body) =>
        {
            bodies[req.RequestUri!.Host] = JsonNode.Parse(body)!;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var apiHttp = new HttpClient(apiStub);
        var apis = new HerrickAI(new() { OpenAI = Api(), Claude = Api(), Gemini = Api(), AzureFoundry = Api(endpoint: Url) }, apiHttp);
        try { await apis.QueryAsync(prompt); throw new Exception("Expected every API to fail"); }
        catch (UnavailableException) { }
        static string Mime(string? url) => url?.Split(';')[0].Replace("data:", "") ?? "";
        static string Join(JsonNode? parts, Func<JsonNode, string?> read) =>
            string.Join("|", parts!.AsArray().Select(p => read(p!)));
        var openai = bodies["api.openai.com"];
        var claude = bodies["api.anthropic.com"];
        var gemini = bodies["generativelanguage.googleapis.com"];
        var foundry = bodies["stub.invalid"]["messages"]!.AsArray();
        var (system, user) = (foundry[0]!, foundry[^1]!);
        Check((string?)openai["instructions"] == "You date houses." &&
            Join(openai["input"]![0]!["content"], p => (string?)p["type"] == "input_image" ? Mime((string?)p["image_url"]) : (string?)p["text"]) == Order &&
            (string?)claude["system"] == "You date houses." &&
            Join(claude["messages"]![0]!["content"], p => (string?)p["source"]?["media_type"] ?? (string?)p["text"]) == Order &&
            (string?)gemini["systemInstruction"]?["parts"]?[0]?["text"] == "You date houses." &&
            Join(gemini["contents"]![0]!["parts"], p => (string?)p["inlineData"]?["mimeType"] ?? (string?)p["text"]) == Order &&
            foundry.Count == 2 && (string?)system["role"] == "system" &&
            (string?)system["content"] == "You date houses." &&
            Join(user["content"], p => p["image_url"] is { } image ? Mime((string?)image["url"]) : (string?)p["text"]) == Order,
            "APIs get text and images in the prompt's order, and its instructions as the system prompt");

        // CLIs without a system prompt get the instructions first; Claude Code gets them as its system prompt.
        var saved = Environment.GetEnvironmentVariable(Trace);
        var trace = Path.Combine(folder, "prompt-trace.txt");
        try
        {
            Environment.SetEnvironmentVariable(Trace, trace);
            var labelled = new Prompt("What color?", "Front:", Part.Image(png)) { Instructions = "Answer in one word." };
            var codex = await new HerrickAI(new() { OpenAI = Cli(), FetchQuota = false }).QueryAsync(labelled);
            var codexInput = (string)JsonNode.Parse(File.ReadAllLines(trace)[^1])!["input"]!;
            var cli = await new HerrickAI(new() { Claude = Cli() })
                .QueryAsync(new Prompt("What color?") { Instructions = "Answer in one word." });
            var claudeRun = JsonNode.Parse(File.ReadAllLines(trace)[^1])!;
            Check(codex.Provider == "openai" && codexInput.StartsWith("Answer in one word.") &&
                codexInput.IndexOf("Front:", StringComparison.Ordinal) < codexInput.IndexOf("[Attached image 1]", StringComparison.Ordinal) &&
                cli.Provider == "claude" && (string?)claudeRun["system"] == "Answer in one word." &&
                !((string)claudeRun["input"]!).Contains("Answer in one word."),
                "CLIs get instructions first, or as Claude Code's system prompt, and labels before their images");
        }
        finally { Environment.SetEnvironmentVariable(Trace, saved); }

        // A schema you write is sent as it is, and an answer that breaks it goes to the next connection.
        const string Built = """{"type":"object","additionalProperties":false,"required":["year"],"properties":{"year":{"type":"integer","minimum":1800}}}""";
        var sentSchemas = new List<string?>();
        var schemaStub = new Stub((req, body) =>
        {
            var format = JsonNode.Parse(body)!["text"]?["format"];
            sentSchemas.Add((bool?)format?["strict"] == true ? format?["schema"]?.ToJsonString() : null);
            var reply = JsonNode.Parse(Good)!;
            reply["output"]![0]!["content"]![0]!["text"] = req.RequestUri!.Host == "api.openai.com"
                ? "{\"year\": 1700}" : "```json\n{\"year\": 1925}\n```";
            return Ok(reply.ToJsonString());
        });
        using var schemaHttp = new HttpClient(schemaStub);
        var schemaClient = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, schemaHttp);
        var dated = await schemaClient.QueryAsync(new Prompt("When was it built?") { Schema = Built });
        Check(dated.Provider == "grok" && dated.Attempts[0].Status == "schema mismatch" &&
            (int?)JsonNode.Parse(dated.AsJson())?["year"] == 1925 &&
            sentSchemas.Count == 2 && sentSchemas.All(s => s == JsonNode.Parse(Built)!.ToJsonString()),
            "A schema you write is enforced, checked, and its mismatches go to the next connection");
        var calls = schemaStub.Calls;
        foreach (var bad in new Func<Task>[]
        {
            () => schemaClient.QueryAsync(new Prompt("x") { Schema = "{not json" }),
            () => schemaClient.QueryAsync<House>(new Prompt("x") { Schema = Built }),
            () => schemaClient.QueryAsync(new Prompt(" ")),
        })
        {
            try { await bad(); throw new Exception("Expected a rejected prompt"); }
            catch (ArgumentException) { }
        }
        Check(schemaStub.Calls == calls, "An invalid schema, a schema with a type, or an empty prompt is refused before sending");
        var typed = await new HerrickAI(new() { OpenAI = Cli(), FetchQuota = false })
            .QueryAsync<House>(new Prompt("What color?", Part.Image(png)));
        Check(typed.Data.Color == "blue", "A Prompt can ask for a type");
    }

    // Plans go first, then anything that bills, each in the order written.
    static async Task CheckBillingOrder()
    {
        var ordered = new HerrickAI(new() { OpenAI = Api(metered: true), Gemini = Cli(), AllowMetered = true })
        {
            CanUse = _ => false
        };
        try { await ordered.QueryAsync("order"); throw new Exception("Expected preflight skips"); }
        catch (UnavailableException e)
        {
            Check(e.Attempts.Select(a => a.Id).SequenceEqual(["gemini-local", "openai-api"]),
                "A plan written after a metered API is still tried first");
        }

        const string Limit = "HERRICK_AI_LIMIT_TEST";
        var saved = Environment.GetEnvironmentVariable(Limit);
        try
        {
            // Grok is used up but pays for overage; Claude Code still has its plan.
            Environment.SetEnvironmentVariable(Limit, "overage");
            var planFirst = await new HerrickAI(new() { Grok = Cli(), Claude = Cli(), AllowMetered = true }).QueryAsync("hello");
            Check(planFirst.Provider == "claude" && planFirst.Attempts is [{ Id: "claude-local", Metered: false }],
                "A plan with allowance goes before another plan's paid overage");
            var overage = await new HerrickAI(new() { Grok = Cli(), Gemini = Cli(), AllowMetered = true }).QueryAsync("hello");
            Check(overage.Provider == "grok" && overage.Attempts is
                [{ Id: "gemini-local", Status: "allowance exhausted", Skipped: true }, { Id: "grok-local", Status: "ok", Metered: true }],
                "Paid overage is tried after the plans, and its attempt is marked metered");
        }
        finally { Environment.SetEnvironmentVariable(Limit, saved); }
    }

    static void CheckDependencyInjection(string folder)
    {
        var services = new ServiceCollection();
        services.AddHerrickAI(new Settings { Gemini = Cli() });
        services.AddHerrickAI(new Settings { Grok = Cli() });
        Check(services.Where(d => d.ServiceType == typeof(HerrickAI)).ToArray() is
            [{ Lifetime: ServiceLifetime.Singleton, ImplementationInstance: HerrickAI }],
            "AddHerrickAI registers one shared client, and a second call keeps the first");
        var path = Path.Combine(folder, "injected.json");
        File.WriteAllText(path, """{ "gemini": { "model": "test-model", "local": {} } }""");
        Check(new ServiceCollection().AddHerrickAI(path).Any(d => d.ImplementationInstance is HerrickAI),
            "AddHerrickAI reads a settings file");
        try
        {
            new ServiceCollection().AddHerrickAI(Path.Combine(folder, "missing.json"));
            throw new Exception("Expected a missing settings file to stop startup");
        }
        catch (FileNotFoundException) { Check(true, "A missing settings file stops the app at startup"); }
    }
}
