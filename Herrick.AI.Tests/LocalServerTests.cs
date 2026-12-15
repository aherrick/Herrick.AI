using System.Net;

namespace Herrick.AI.Tests;

/// <summary>Model servers on this machine: Ollama and Foundry Local, reached only over loopback and without keys.</summary>
public class LocalServerTests : OfflineTest
{
    static Stub Servers() => new((req, body) =>
    {
        if (!req.RequestUri!.IsLoopback || req.Headers.Authorization != null || req.Headers.Contains("api-key"))
            throw new Exception("Unexpected local destination or credentials");
        switch (req.RequestUri.AbsolutePath)
        {
            case "/api/tags": return Ok("""{"models":[{"name":"skip-cloud"},{"name":"on-device"}]}""");
            case "/api/chat":
                Assert.True(body.Contains("on-device") && !body.Contains("format"),
                    "Ollama selects an installed model and forwards the prompt");
                return Ok("""{"model":"on-device","done":true,"message":{"content":"{\"color\":\"blue\"}"},"prompt_eval_count":24,"eval_count":6}""");
            case "/openai/loadedmodels": return Ok("""["local-phi"]""");
            case "/v1/chat/completions":
                Assert.True(body.Contains("local-phi"), "Foundry Local uses the loaded model ID");
                return Ok("""{"choices":[{"finish_reason":"stop","message":{"content":"hello"}}]}""");
            default: return new(HttpStatusCode.NotFound);
        }
    });

    [Fact]
    public async Task OllamaPicksAnInstalledModel()
    {
        using var http = new HttpClient(Servers());
        var typed = await new HerrickAI(new() { Ollama = new("auto", Local: new()) }, http).QueryAsync("Return JSON with a color.");
        Assert.True(typed.Text.Contains("blue") && typed.Usage?.TotalTokens == 30, "Ollama text result and usage");
    }

    [Fact]
    public async Task FoundryLocalUsesTheLoadedChatModel()
    {
        using var http = new HttpClient(Servers());
        var result = await new HerrickAI(new()
        {
            FoundryLocal = new("auto", Local: new(Endpoint: "http://127.0.0.1:54321/v1"))
        }, http).QueryAsync("hello");
        Assert.True(result.Text == "hello" && result.Model == "local-phi" && result.Provider == "foundryLocal",
            "Foundry Local inference");
        // Without an endpoint, the foundry CLI says where the server is and which models it has loaded.
        var auto = await new HerrickAI(new() { FoundryLocal = new("auto", Local: new(CliPath: FakeCli.Exe)) }, http)
            .QueryAsync("hello");
        Assert.True(auto.Model == "local-phi" && auto.Attempts.Single().Model == "local-phi",
            "Foundry CLI discovery skips embedding models and reports the loaded chat model");
    }

    [Fact]
    public void LocalServersMustBeOnThisMachine()
    {
        using var http = new HttpClient(Servers());
        Assert.ThrowsAny<ArgumentException>(() =>
            new HerrickAI(new() { Ollama = new("test", Local: new(Endpoint: "https://remote.invalid")) }, http));
    }
}
