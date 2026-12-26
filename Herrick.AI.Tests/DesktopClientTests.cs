using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>The client for Herrick.AI.Desktop: what it sends, and the answers, attempts and errors it reads back.</summary>
public class DesktopClientTests : OfflineTest
{
    static readonly DateTimeOffset Reset = DateTimeOffset.FromUnixTimeSeconds(2000000000);

    // What the Desktop puts beside an answer or an error: every attempt, as the SDK records it.
    static readonly Attempt[] Attempts =
    [
        new("r1", "openai-cli", "allowance exhausted", Skipped: true, Provider: "openai", Mode: "cli", Model: "gpt-6.1-sol",
            RetryAt: Reset, Limits: [new("5-hour", 0, LimitUnit.Percent, Reset)]),
        new("r1", "claude-cli", "ok", Provider: "claude", Mode: "cli", Model: "claude-reported", Effort: "medium",
            ElapsedMilliseconds: 1200, Usage: new(10, 4, ApiEquivalentUsd: 0.001m))
    ];

    // The Desktop writes JSON as ASP.NET does, with the web defaults.
    static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web)) };

    static HttpResponseMessage Answer(string content, params Attempt[] attempts) => Json(HttpStatusCode.OK, new
    {
        model = "claude-reported", choices = new[] { new { message = new { content } } },
        herrick = new { model = "claude-opus-5-5", attempts }
    });

    [Fact]
    public async Task ATypedAnswerComesBackWithItsAttempts()
    {
        var image = Photo("front.png");
        JsonNode? sent = null;
        HttpRequestMessage? request = null;
        using var http = new HttpClient(new Stub((req, body) =>
        {
            (request, sent) = (req, JsonNode.Parse(body));
            return Answer("""{"color":"blue"}""", Attempts);
        }));
        var house = await new HerrickDesktop("my-app", http: http)
            .QueryAsync<House>(new Prompt("Describe:", Part.Image(image)) { Instructions = "Be brief." });
        Assert.True(house.Data.Color == "blue" && house.Model == "claude-reported" &&
            house.Route is { Id: "claude-cli", Model: "claude-opus-5-5", Effort: "medium" } &&
            house.Attempts is [{ Id: "openai-cli", Skipped: true, Limits: [{ Unit: LimitUnit.Percent }] }, { Status: "ok" }] &&
            house.Attempts[0].Limits![0].ResetsAt == Reset && house.Usage is { TotalTokens: 14, ApiEquivalentUsd: 0.001m },
            "A typed answer, the connection that gave it and every attempt come back as the SDK's own types");
        var messages = sent!["messages"]!.AsArray();
        Assert.True(request!.RequestUri == new Uri("http://localhost:7341/v1/chat/completions") &&
            request.Headers.GetValues("X-Herrick-App").Single() == "my-app" &&
            (string?)messages[0]!["role"] == "system" && (string?)messages[0]!["content"] == "Be brief." &&
            (string?)messages[1]!["content"]![0]!["text"] == "Describe:" &&
            (string?)messages[1]!["content"]![1]!["image_url"]!["url"] == "data:image/png;base64,AQID" &&
            sent["response_format"]?["json_schema"]?["schema"]?["properties"]?["color"] != null,
            "The request names the app, and carries the instructions, the text and image in order, and the type's schema");
    }

    [Fact]
    public async Task NoAnswerAndBadRequestsBecomeTheSdksErrors()
    {
        var status = HttpStatusCode.ServiceUnavailable;
        using var http = new HttpClient(new Stub((_, _) => status == HttpStatusCode.BadRequest
            ? Json(status, new { error = new { message = "The app sent no settings." } })
            : Json(status, new { error = new { message = "openai-cli (allowance exhausted)" }, herrick = new { attempts = Attempts[..1] } })));
        var ai = new HerrickDesktop("my-app", http: http);
        var unavailable = await Assert.ThrowsAsync<UnavailableException>(() => ai.QueryAsync("hello"));
        status = HttpStatusCode.BadRequest;
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => ai.QueryAsync("hello"));
        var unread = await Assert.ThrowsAsync<ArgumentException>(() => ai.GetAvailabilityAsync());
        Assert.True(unavailable.Attempts is [{ Id: "openai-cli", Skipped: true }] && unavailable.RetryAt == Reset &&
            refused.Message == "The app sent no settings." && unread.Message == refused.Message,
            "No answer throws UnavailableException with the attempts, and a refused request ArgumentException");

        using var down = new HttpClient(new Stub((_, _) => throw new HttpRequestException("Connection refused")));
        var before = DateTimeOffset.UtcNow;
        var notRunning = await Assert.ThrowsAsync<UnavailableException>(() =>
            new HerrickDesktop("my-app", http: down).QueryAsync("hello"));
        var check = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new HerrickDesktop("my-app", http: down).GetAvailabilityAsync());
        Assert.True(notRunning.Attempts is [{ Id: "desktop", Skipped: true }] && notRunning.RetryAt >= before.AddMinutes(1) &&
            check.Message.Contains("isn't running"),
            "A Desktop that isn't running is a skip to try again in a minute, and its allowances can't be read");
    }

    [Fact]
    public async Task WaitingForAvailabilitySendsAgainOnceAConnectionReopens()
    {
        var calls = 0;
        using var http = new HttpClient(new Stub((_, _) => ++calls == 1
            ? Json(HttpStatusCode.ServiceUnavailable, new { herrick = new { attempts = new[]
                { new Attempt("r1", "claude-cli", "rate limited", Skipped: true, RetryAt: DateTimeOffset.UtcNow.AddMilliseconds(500)) } } })
            : Answer("hello", Attempts[1])));
        var answer = await new HerrickDesktop("my-app", http: http) { WaitForAvailability = true }.QueryAsync("hello");
        Assert.True(answer.Text == "hello" && answer.Route.Id == "claude-cli" && calls == 2,
            "With WaitForAvailability, a prompt nothing could take is sent again once a connection reopens");

        // Task.Delay can't wait years, so a far reset still waits, until cancelled.
        using var closed = new HttpClient(new Stub((_, _) => Json(HttpStatusCode.ServiceUnavailable, new { herrick = new
            { attempts = new[] { new Attempt("r2", "claude-cli", "allowance exhausted", Skipped: true, RetryAt: Reset) } } })));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HerrickDesktop("my-app", http: closed) { WaitForAvailability = true }.QueryAsync("hello", cancel.Token));
    }

    [Fact]
    public async Task AnAnswerSaysWhichAccountGaveIt()
    {
        using var http = new HttpClient(new Stub((_, _) =>
            Answer("hello", new Attempt("r1", "claude-cli-work", "ok", Provider: "claude", Mode: "cli", Model: "m"))));
        var answer = await new HerrickDesktop("my-app", http: http).QueryAsync("hello");
        Assert.True(answer.Route is { Id: "claude-cli-work", Provider: "claude" },
            "The connection that answered keeps the name the Desktop gives it, and its provider");
    }

    [Fact]
    public async Task ConnectionsComeBackAsAvailability()
    {
        var asked = new List<string>();
        using var http = new HttpClient(new Stub((req, _) =>
        {
            asked.Add($"{req.Method} {req.RequestUri!.PathAndQuery}");
            return Json(HttpStatusCode.OK, new[]
            {
                new { id = "claude-cli", provider = "claude", mode = "cli", model = "claude-opus-5-5", effort = (string?)"medium",
                    payAsYouGo = false, allowPayAsYouGo = false, reservePercent = 25, price = (Price?)null,
                    status = "reserve reached", retryAt = (DateTimeOffset?)Reset, checkedAt = (DateTimeOffset?)Reset,
                    limits = new[] { new Limit("5-hour", 20, LimitUnit.Percent, Reset) }, monthlyBudget = (decimal?)null,
                    spentThisMonth = 0m, budgetResetsOn = (int?)null, budgetResetsAt = (DateTimeOffset?)null,
                    resets = (SavedResets?)new(1, Reset) },
                new { id = "azureFoundry-api-2", provider = "azureFoundry", mode = "api", model = "gpt-6.1-sol", effort = (string?)null,
                    payAsYouGo = true, allowPayAsYouGo = true, reservePercent = 0, price = (Price?)new Price(2, 10, 0.1m),
                    status = "available", retryAt = (DateTimeOffset?)null, checkedAt = (DateTimeOffset?)null,
                    limits = Array.Empty<Limit>(), monthlyBudget = (decimal?)149.80m, spentThisMonth = 12.5m,
                    budgetResetsOn = (int?)14, budgetResetsAt = (DateTimeOffset?)Reset, resets = (SavedResets?)null }
            });
        }));
        var connections = await new HerrickDesktop("my-app", http: http).GetAvailabilityAsync(refresh: true);
        Assert.True(asked.SequenceEqual(["GET /api/connections?refresh=true"]) && connections is
            [{ Route: { Id: "claude-cli", ReservePercent: 25, Effort: "medium" }, Status: "reserve reached",
                IsAvailable: false, SpentThisMonth: null, Limits: [{ Remaining: 20 }] },
             { Route: { Id: "azureFoundry-api-2", Provider: "azureFoundry", PayAsYouGo: true, AllowPayAsYouGo: true, MonthlyBudget: 149.80m,
                BudgetResetsOn: 14, Price.Input: 2 }, IsAvailable: true, SpentThisMonth: 12.5m }] &&
            connections[0].RetryAt == Reset && connections[0] is { BudgetResetsAt: null, Route.BudgetResetsOn: 1 } &&
            connections[1].BudgetResetsAt == Reset && connections[0].Resets == new SavedResets(1, Reset) &&
            connections[1].Resets == null,
            "A refresh is asked for, and each connection comes back with its allowances, resets and budget, and when it starts over");
    }

    [Fact]
    public async Task TheAppsSettingsGoWithEveryRequest()
    {
        var own = Path.Combine(Folder, "ai.json");
        await File.WriteAllTextAsync(own, """
            // This app's own connections, in its order
            { "openai": { "cli": {} }, "claude": { "model": "claude-opus-5-5", "cli": { "reservePercent": 25 } }, }
            """);
        var sent = new List<string>();
        using var http = new HttpClient(new Stub((req, _) =>
        {
            sent.Add(req.Headers.GetValues("X-Herrick-Settings").Single());
            return req.RequestUri!.AbsolutePath == "/api/connections"
                ? Json(HttpStatusCode.OK, Array.Empty<object>())
                : Answer("hello", Attempts[1]);
        }));
        var ai = new HerrickDesktop("my-app", http: http) { SettingsPath = own };
        await ai.QueryAsync("hello");
        await ai.GetAvailabilityAsync();
        const string oneLine = """{"openai":{"cli":{}},"claude":{"model":"claude-opus-5-5","cli":{"reservePercent":25}}}""";
        Assert.True(sent is [oneLine, oneLine], "The app's ai.json goes with prompts and readings as one line without its comments");
        Assert.True(new HerrickDesktop("my-app").SettingsPath is { } found && Path.GetFileName(found) == "ai.json" &&
            Path.IsPathFullyQualified(found) && File.Exists(found),
            "By default, the ai.json in the working directory or beside the app");

        await File.WriteAllTextAsync(own, """{ "openai": """);
        var broken = await Assert.ThrowsAsync<JsonException>(() => ai.QueryAsync("hello"));
        File.Delete(own);
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => ai.QueryAsync("hello"));
        Assert.True(broken.Message.StartsWith(own) && missing.FileName == own && sent.Count == 2,
            "A broken or missing ai.json stops the prompt before it is sent");
    }

    [Fact]
    public async Task SettingsMadeInCodeGoInstead()
    {
        // Every provider, in another order than Settings declares them in.
        var settings = new Settings
        {
            FetchQuota = false, TimeoutSeconds = 60,
            Ollama = new("llama"),
            FoundryLocal = new("qwen", "http://localhost:5272"),
            OpenAICompatible = new("deepseek", Api: [new(Var(Key), "https://x.invalid/v1", AllowPayAsYouGo: false)]),
            AzureFoundry = new("deployment", Api: [new(Var(Key), Var(Url), MonthlyBudget: 149.80m, BudgetResetsOn: 14)],
                Price: new(2, 10, 0.5m)),
            ChatGPT = new("gpt-6.3-astra", Folder, NewChat: true, Effort: "high"),
            Copilot = new("claude-sonnet-5.5", Cli: [new()]),
            Claude = new("claude-opus-5-5", "low", Cli: [new(ReservePercent: 25), new(Home: Folder)],
                Api: [new(Var(Key), Workspace: "wrkspc_1", Batch: true)]),
            OpenAI = Api(),
            Grok = Cli(),
            Gemini = Cli()
        };
        string sent = null!;
        using var http = new HttpClient(new Stub((req, _) =>
        {
            sent = req.Headers.GetValues("X-Herrick-Settings").Single();
            return Answer("hello", Attempts[1]);
        }));
        await new HerrickDesktop("my-app", settings, http: http).QueryAsync("hello");
        var read = Settings.Parse(sent);
        Assert.True(read is { FetchQuota: false, TimeoutSeconds: 60 } && read.Routes().SequenceEqual(settings.Routes()),
            "Settings made in code reach the Desktop as they are, with the providers in the order they were set");
    }
}
