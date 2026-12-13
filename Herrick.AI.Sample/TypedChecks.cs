using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI;

static partial class Checks
{
    enum HouseStyle { Modern, Traditional }
    record Neighborhood(House[] Houses, string? Note, HouseStyle Style);

    static async Task CheckTypedRequests()
    {
        static string ResponseBody(string text)
        {
            var body = JsonNode.Parse(Good)!;
            body["output"]![0]!["content"]![0]!["text"] = text;
            return body.ToJsonString();
        }

        var fallbackStub = new Stub((request, body) =>
        {
            var sent = JsonNode.Parse(body)!;
            var format = sent["text"]?["format"];
            if ((string?)format?["type"] != "json_schema" || (bool?)format?["strict"] != true ||
                format?["schema"]?["properties"]?["color"] == null ||
                (bool?)format?["schema"]?["additionalProperties"] != false)
                throw new Exception("Missing native schema generated from House");
            return Ok(ResponseBody(request.RequestUri!.Host == "api.openai.com"
                ? "{\"color\":42}" : "```json\n{color:'red',}\n```"));
        });
        using var fallbackHttp = new HttpClient(fallbackStub);
        var client = new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, fallbackHttp);
        var result = await client.QueryAsync<House>("Describe a red house.");
        Check(result.Data.Color == "red" && result.Provider == "grok" && result.Attempts[0].Status == "schema mismatch" &&
            result.JsonRepair != null && result.Text.StartsWith("```") && fallbackStub.Calls == 2,
            "QueryAsync<T> generates a schema, validates output, repairs JSON and fails over");

        foreach (var name in new[] { "gemini", "claude", "azureFoundry", "ollama", "foundryLocal" })
        {
            var stub = new Stub((_, body) =>
            {
                var sent = JsonNode.Parse(body)!;
                JsonNode? schema = name switch
                {
                    "gemini" => sent["generationConfig"]?["responseJsonSchema"],
                    "claude" => sent["output_config"]?["format"]?["schema"],
                    "azureFoundry" => sent["response_format"]?["json_schema"]?["schema"],
                    "ollama" => sent["format"],
                    _ => JsonNode.Parse(sent["messages"]![0]!["content"]!.ToString()
                        .Replace("Return only JSON matching this schema. ", ""))
                };
                if (schema?["properties"]?["color"] == null) throw new Exception("Missing " + name + " schema");
                return Ok(name switch
                {
                    "gemini" => """{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"color\":\"blue\"}"}]}}]}""",
                    "claude" => """{"stop_reason":"end_turn","content":[{"type":"text","text":"{\"color\":\"blue\"}"}]}""",
                    "ollama" => """{"done":true,"message":{"content":"{\"color\":\"blue\"}"}}""",
                    _ => """{"choices":[{"finish_reason":"stop","message":{"content":"{\"color\":\"blue\"}"}}]}"""
                });
            });
            using var http = new HttpClient(stub);
            var settings = name switch
            {
                "gemini" => new Settings { Gemini = Api() },
                "claude" => new Settings { Claude = Api() },
                "azureFoundry" => new Settings { AzureFoundry = Api(endpoint: Url) },
                "ollama" => new Settings { Ollama = new("local-model", Local: new()) },
                _ => new Settings { FoundryLocal = new("local-model", Local: new(Endpoint: "http://127.0.0.1:54321")) }
            };
            var typed = await new HerrickAI(settings, http).QueryAsync<House>("Describe a house.");
            Check(typed.Data.Color == "blue", name + " receives the generated type schema");
        }

        foreach (var settings in new[] { new Settings { Gemini = Cli() }, new Settings { Grok = Cli() } })
        {
            var typed = await new HerrickAI(settings).QueryAsync<House>("Describe a house.");
            Check(typed.Data.Color == "blue", typed.Provider + " CLI receives its native JSON schema flag");
        }
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
        try
        {
            await File.WriteAllBytesAsync(image, [1, 2, 3]);
            var typed = await new HerrickAI(new() { OpenAI = Cli() }).QueryAsync<House>("color?", [image]);
            Check(typed.Data.Color == "blue", "Codex receives a schema file with a typed image request");
        }
        finally { File.Delete(image); }

        var nestedStub = new Stub((_, _) => Ok(ResponseBody(
            """{"houses":[{"color":"green"}],"note":null,"style":"Modern"}""")));
        using var nestedHttp = new HttpClient(nestedStub);
        var nested = await new HerrickAI(new() { Grok = Api() }, nestedHttp)
            .QueryAsync<Neighborhood>("Describe a neighborhood.");
        Check(nested.Data.Houses[0].Color == "green" && nested.Data.Note == null &&
            nested.Data.Style == HouseStyle.Modern, "Typed schemas handle nested objects, arrays, nullability and enums");

        var invalidStub = new Stub((_, _) => Ok(ResponseBody("{}")));
        using var invalidHttp = new HttpClient(invalidStub);
        try
        {
            await new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, invalidHttp).QueryAsync<House>("Describe a house.");
            throw new Exception("Expected schema failures");
        }
        catch (UnavailableException e)
        {
            Check(e.Attempts.Count == 2 && e.Attempts.All(a => a.Status == "schema mismatch"),
                "Missing typed properties are rejected before a provider is accepted");
        }
    }
}
