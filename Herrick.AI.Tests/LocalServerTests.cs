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
            case "/api/chat":
                Assert.True(body.Contains("on-device") && !body.Contains("format"),
                    "Ollama asks for the model in the settings and forwards the prompt");
                return Ok("""{"model":"on-device","done":true,"message":{"content":"{\"color\":\"blue\"}"},"prompt_eval_count":24,"eval_count":6}""");
            case "/v1/chat/completions":
                Assert.True(body.Contains("local-phi"), "Foundry Local asks for the model in the settings");
                return Ok("""{"choices":[{"finish_reason":"stop","message":{"content":"hello"}}]}""");
            default: return new(HttpStatusCode.NotFound);
        }
    });

    [Fact]
    public async Task OllamaAnswersWithTheModelInTheSettings()
    {
        using var http = new HttpClient(Servers());
        var typed = await new HerrickAI(new() { Ollama = new("on-device") }, http).QueryAsync("Return JSON with a color.");
        Assert.True(typed.Text.Contains("blue") && typed.Usage?.TotalTokens == 30 && typed.Route.Id == "ollama",
            "Ollama text result and usage");
        const string Variable = "HERRICK_AI_TEST_OLLAMA";
        try
        {
            Environment.SetEnvironmentVariable(Variable, "http://127.0.0.1:11434");
            var named = await new HerrickAI(new() { Ollama = new("on-device", Endpoint: Var(Variable)) }, http)
                .QueryAsync("Return JSON with a color.");
            Assert.True(named.Text.Contains("blue"), "An endpoint may come from ${NAME}");
        }
        finally { Environment.SetEnvironmentVariable(Variable, null); }
        var cloud = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickAI(new() { Ollama = new("gpt-oss:120b-cloud") }, http).QueryAsync("hello"));
        Assert.True(cloud.Attempts is [{ Status: "Ollama cloud model disabled" }], "Ollama's cloud models are refused");
    }

    [Fact]
    public async Task FoundryLocalAnswersWithTheModelInTheSettings()
    {
        using var http = new HttpClient(Servers());
        var result = await new HerrickAI(new()
        {
            FoundryLocal = new("local-phi", Endpoint: "http://127.0.0.1:54321/v1")
        }, http).QueryAsync("hello");
        Assert.True(result.Text == "hello" && result.Model == "local-phi" && result.Provider == "foundryLocal",
            "Foundry Local inference");
        // Without an endpoint, the foundry CLI says where the server is.
        var found = await new HerrickAI(new() { FoundryLocal = new("local-phi", CliPath: FakeCli.Exe) }, http)
            .QueryAsync("hello");
        Assert.True(found.Model == "local-phi" && found.Attempts.Single() is { Id: "foundryLocal", Model: "local-phi" },
            "The foundry CLI finds the server");
    }

    [Fact]
    public void LocalServersMustBeOnThisMachine()
    {
        using var http = new HttpClient(Servers());
        Assert.ThrowsAny<ArgumentException>(() =>
            new HerrickAI(new() { Ollama = new("test", Endpoint: "https://remote.invalid") }, http));
    }
}
