using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>Answers as JSON: the optional cleanup, and typed requests with a schema made from the type.</summary>
public class JsonTests : OfflineTest
{
    /// <summary>A Responses answer with this text.</summary>
    static string Answer(string text)
    {
        var body = JsonNode.Parse(Good)!;
        body["output"]![0]!["content"]![0]!["text"] = text;
        return body.ToJsonString();
    }

    static async Task<Result> Response(string text)
    {
        using var http = new HttpClient(new Stub((_, _) => Ok(Answer(text))));
        return await new HerrickAI(new() { Grok = Api() }, http).QueryAsync("Return JSON.");
    }

    [Fact]
    public async Task CleanupFixesCommonMistakesAndNothingElse()
    {
        var valid = """{"inside":"```json [1] ```","text":"ok"}""";
        Assert.True((await Response(valid)).AsJson() == valid, "Valid JSON stays unchanged");
        foreach (var example in new[] { "```json\n{color:'red',}\n```", "Answer: {color:'red'}",
            "'''json\n{'color':'red'}\n'''", JsonSerializer.Serialize("{\"color\":\"red\"}") })
            Assert.True(JsonSerializer.Deserialize<House>((await Response(example)).AsJson(), JsonSerializerOptions.Web)?.Color == "red",
                "Optional cleanup handles wrappers and common JSON mistakes");
        // An empty answer is refused by routing before there is a Result.
        foreach (var bad in new[] { "nothing", "{bad:", "{} {}", "[}" })
        {
            var response = await Response(bad);
            Assert.ThrowsAny<JsonException>(() => response.AsJson());
        }
    }

    [Fact]
    public async Task CleanupRunsOnceAndIsLoggedWithoutTheAnswer()
    {
        var raw = "```json\n{color:'red',}\n```";
        var stub = new Stub((_, body) =>
        {
            var sent = JsonNode.Parse(body)!;
            if (sent["text"] != null || sent["response_format"] != null || sent["instructions"] != null ||
                !body.Contains("Return JSON"))
                throw new Exception("Prompt must control the output format");
            return Ok(Answer(raw));
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { Grok = Api(), LogToFile = true, LogDirectory = Folder }, http);
        var result = await client.QueryAsync("Return JSON with a color property.");
        Assert.True(result.Text == raw && result.JsonRepair == null, "QueryAsync returns the provider's original text");
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => result.AsJson())));
        Assert.True(result.JsonRepair != null && result.Text == raw && stub.Calls == 1,
            "Optional JSON cleanup is cached per response and never resubmits");
        var lines = File.ReadAllLines(client.LogPath!);
        Assert.True(lines.Length == 3 && lines.Select(l => JsonNode.Parse(l)!["requestId"]!.ToString()).Distinct().Count() == 1 &&
            lines.All(l => !l.Contains("Return JSON") && !l.Contains("color:")),
            "Diagnostics record one cleanup and exclude prompts and answers");
    }

    [Fact]
    public async Task AnAnswerThatCantBeUsedIsLoggedWithWhy()
    {
        using var http = new HttpClient(new Stub((request, _) =>
            Ok(Answer(request.RequestUri!.Host == "api.openai.com" ? "{\"color\":42}" : "{} {}"))));
        var client = new HerrickAI(new() { OpenAI = Api(), Grok = Api(), LogToFile = true, LogDirectory = Folder }, http);
        await Assert.ThrowsAsync<UnavailableException>(() => client.QueryAsync<House>("Describe a red house."));
        var records = File.ReadLines(client.LogPath!).Select(l => JsonNode.Parse(l)!).ToArray();
        var unread = records.Where(r => (string?)r["kind"] == "unread").Select(r => r["details"]!).ToArray();
        Assert.True(unread is [var mismatch, var ambiguous] && (string?)mismatch["text"] == "{\"color\":42}" &&
            ((string?)mismatch["why"])!.StartsWith("schema mismatch: /color", StringComparison.Ordinal) &&
            (string?)ambiguous["text"] == "{} {}" && (string?)ambiguous["why"] == "Ambiguous JSON." &&
            records.Where(r => (string?)r["kind"] == "start").All(r => (int?)r["details"]!["images"] == 0) &&
            records.All(r => !r.ToJsonString().Contains("red house")),
            "An answer that can't be used is logged with why, each attempt with how many images it sent, and no prompt");
    }

    [Fact]
    public async Task ATypeBecomesASchemaThatIsCheckedAndRepaired()
    {
        var stub = new Stub((request, body) =>
        {
            var format = JsonNode.Parse(body)!["text"]?["format"];
            if ((string?)format?["type"] != "json_schema" || (bool?)format?["strict"] != true ||
                format?["schema"]?["properties"]?["color"] == null ||
                (bool?)format?["schema"]?["additionalProperties"] != false)
                throw new Exception("Missing native schema generated from House");
            return Ok(Answer(request.RequestUri!.Host == "api.openai.com" ? "{\"color\":42}" : "```json\n{color:'red',}\n```"));
        });
        using var http = new HttpClient(stub);
        var result = await new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http).QueryAsync<House>("Describe a red house.");
        Assert.True(result.Data.Color == "red" && result.Provider == "grok" && result.Attempts[0].Status == "schema mismatch: /color: Value is \"integer\" but should be \"string\", not 42" &&
            result.JsonRepair != null && result.Text.StartsWith("```") && stub.Calls == 2,
            "QueryAsync<T> generates a schema, validates output, repairs JSON and fails over");
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("claude")]
    [InlineData("azureFoundry")]
    [InlineData("openaiCompatible")]
    [InlineData("ollama")]
    [InlineData("foundryLocal")]
    public async Task EachApiGetsTheTypesSchema(string name)
    {
        var stub = new Stub((_, body) =>
        {
            var sent = JsonNode.Parse(body)!;
            JsonNode? schema = name switch
            {
                "gemini" => sent["generationConfig"]?["responseJsonSchema"],
                "claude" => sent["tools"]?[0]?["input_schema"],
                "azureFoundry" or "openaiCompatible" => sent["response_format"]?["json_schema"]?["schema"],
                "ollama" => sent["format"],
                _ => JsonNode.Parse(sent["messages"]![0]!["content"]!.ToString()
                    .Replace("Return only JSON matching this schema. ", ""))
            };
            if (schema?["properties"]?["color"] == null) throw new Exception("Missing " + name + " schema");
            return Ok(name switch
            {
                "gemini" => """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"color\":\"blue\"}"}]}}]}""",
                "claude" => """{"stop_reason":"tool_use","content":[{"type":"tool_use","id":"t1","name":"answer","input":{"color":"blue"}}]}""",
                "ollama" => """{"done":true,"message":{"content":"{\"color\":\"blue\"}"}}""",
                _ => """{"choices":[{"finish_reason":"stop","message":{"content":"{\"color\":\"blue\"}"}}]}"""
            });
        });
        using var http = new HttpClient(stub);
        var settings = name switch
        {
            "gemini" => new Settings { Gemini = Api() },
            "claude" => new Settings { Claude = Api() },
            "azureFoundry" => new Settings { AzureFoundry = Api(endpoint: Var(Url)) },
            "openaiCompatible" => new Settings { OpenAICompatible = Api(endpoint: "https://stub.invalid/v1") },
            "ollama" => new Settings { Ollama = new("local-model") },
            _ => new Settings { FoundryLocal = new("local-model", Endpoint: "http://127.0.0.1:54321") }
        };
        var typed = await new HerrickAI(settings, http).QueryAsync<House>("Describe a house.");
        Assert.True(typed.Data.Color == "blue", name + " receives the generated type schema");
    }

    [Fact]
    public async Task EachCliGetsTheTypesSchema()
    {
        foreach (var settings in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
        {
            var typed = await new HerrickAI(settings).QueryAsync<House>("Describe a house.");
            Assert.True(typed.Data.Color == "blue", typed.Provider + " CLI receives its native JSON schema flag");
        }
        var image = Path.Combine(Folder, "house.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var codex = await new HerrickAI(new() { OpenAI = Cli() }).QueryAsync<House>("color?", [image]);
        Assert.True(codex.Data.Color == "blue", "Codex receives a schema file with a typed image request");
    }

    [Fact]
    public async Task SchemasHandleNestedTypesAndRejectMissingProperties()
    {
        using var nestedHttp = new HttpClient(new Stub((_, _) => Ok(Answer(
            """{"houses":[{"color":"green"}],"note":null,"style":"Modern"}"""))));
        var nested = await new HerrickAI(new() { Grok = Api() }, nestedHttp).QueryAsync<Neighborhood>("Describe a neighborhood.");
        Assert.True(nested.Data.Houses[0].Color == "green" && nested.Data.Note == null &&
            nested.Data.Style == HouseStyle.Modern, "Typed schemas handle nested objects, arrays, nullability and enums");

        using var invalidHttp = new HttpClient(new Stub((_, _) => Ok(Answer("{}"))));
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() =>
            new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, invalidHttp).QueryAsync<House>("Describe a house."));
        Assert.True(e.Attempts.Count == 2 && e.Attempts.All(a => a.Status.StartsWith("schema mismatch: the answer: Required properties", StringComparison.Ordinal)),
            "Missing typed properties are rejected before a provider is accepted");
    }
}
