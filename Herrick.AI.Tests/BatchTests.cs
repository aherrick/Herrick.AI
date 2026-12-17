using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>Batches: native batch APIs where configured, one prompt at a time otherwise, and never a paid job twice.</summary>
public class BatchTests : OfflineTest
{
    [Fact]
    public async Task ABatchIsReadWithTheKeyOfTheConnectionThatTookIt()
    {
        var keys = new List<string?>();
        using var http = new HttpClient(new Stub((req, _) =>
        {
            keys.Add(req.Headers.Authorization?.Parameter);
            return Ok("""{"id":"batch_1","status":"in_progress"}""");
        }));
        var client = new HerrickAI(Settings.Parse("""
            {
              "openai": { "model": "m", "api": { "key": "personal-key" } },
              "openaiWork": { "provider": "openai", "model": "m", "api": { "key": "work-key" } }
            }
            """), http);
        var work = JsonSerializer.Deserialize<BatchJob>(JsonSerializer.Serialize(
            new BatchJob("openai", "batch_1", "m", ["a"]) { Name = "openaiWork" }))!;
        var saved = JsonSerializer.Deserialize<BatchJob>("""{"Provider":"openai","Id":"batch_1","Model":"m","RequestIds":["a"]}""")!;
        Assert.True(!(await client.GetBatchStatusAsync(work)).IsCompleted &&
            !(await client.GetBatchStatusAsync(saved)).IsCompleted && keys.SequenceEqual(["work-key", "personal-key"]),
            "A saved batch keeps the name of the connection that took it, and one saved before names had its provider's");
    }

    async Task<BatchRequest[]> Requests()
    {
        var image = Path.Combine(Folder, "batch.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        return
        [
            new("a", "PRIVATE-BATCH-PROMPT a", [image]),
            new("b", "PRIVATE-BATCH-PROMPT b"),
            new("c", "PRIVATE-BATCH-PROMPT c")
        ];
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("claude")]
    [InlineData("gemini")]
    public async Task NativeBatchesSubmitOnceAndReadResultsLater(string name)
    {
        var requests = await Requests();
        var complete = false;
        var submissions = 0;
        var downloads = 0;
        var stub = new Stub((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Headers.Authorization?.ToString() != (name == "openai" ? "Bearer offline" : null) ||
                name == "claude" && !req.Headers.Contains("x-api-key") ||
                name == "gemini" && !req.Headers.Contains("x-goog-api-key"))
                throw new Exception("Missing batch authentication");
            if (path == "/v1/files")
            {
                if (!body.Contains("custom_id") || !body.Contains("AQID") || !body.Contains("json_schema"))
                    throw new Exception("OpenAI JSONL must reuse image and typed request formatting");
                return Ok("""{"id":"file_input"}""");
            }
            if (req.Method == HttpMethod.Post)
            {
                submissions++;
                if (name != "openai" && (!body.Contains("AQID") || !body.Contains("color") ||
                    !body.Contains("PRIVATE-BATCH-PROMPT")))
                    throw new Exception("Missing inline requests");
                return Ok(name == "gemini" ? """{"name":"batches/test"}""" : """{"id":"batch_test"}""");
            }
            if (path.EndsWith("/content") || path.EndsWith("/results"))
            {
                downloads++;
                if (name == "openai")
                    return Ok(path.Contains("file_error") ?
                        """{"custom_id":"c","error":{"code":"batch_expired"}}""" :
                        """
                        {"custom_id":"b","response":{"status_code":200,"body":{"status":"completed","output":[{"type":"message","content":[{"text":"{\"color\":\"blue\"}"}]}],"usage":{"input_tokens":10,"output_tokens":4}}}}
                        {"custom_id":"a","response":{"status_code":200,"body":{"status":"completed","output":[{"type":"message","content":[{"text":"{}"}]}]}}}
                        """);
                return Ok("""
                    {"custom_id":"b","result":{"type":"succeeded","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"{\"color\":\"blue\"}"}],"usage":{"input_tokens":10,"output_tokens":4}}}}
                    {"custom_id":"c","result":{"type":"expired"}}
                    {"custom_id":"a","result":{"type":"succeeded","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"{}"}]}}}
                    """);
            }
            if (name == "openai") return Ok(complete ?
                """{"id":"batch_test","status":"completed","output_file_id":"file_output","error_file_id":"file_error"}""" :
                """{"id":"batch_test","status":"in_progress"}""");
            if (name == "claude") return Ok(complete ?
                """{"id":"batch_test","processing_status":"ended"}""" :
                """{"id":"batch_test","processing_status":"in_progress"}""");
            return Ok(complete ?
                """
                {"name":"batches/test","done":true,"metadata":{"state":"JOB_STATE_SUCCEEDED"},"response":{"inlinedResponses":{"inlinedResponses":[
                  {"response":{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{}"}]}}]}},
                  {"response":{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"color\":\"blue\"}"}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":4}}},
                  {"error":{"code":13}}
                ]}}}
                """ :
                """{"name":"batches/test","done":false,"metadata":{"state":"JOB_STATE_RUNNING"}}""");
        });
        using var http = new HttpClient(stub);
        var logs = Path.Combine(Folder, "batch-" + name);
        var settings = name switch
        {
            "openai" => new Settings { OpenAI = Api(), LogToFile = true, LogDirectory = logs },
            "claude" => new Settings { Claude = Api(), LogToFile = true, LogDirectory = logs },
            _ => new Settings { Gemini = Api(), LogToFile = true, LogDirectory = logs }
        };
        var job = await new HerrickAI(settings, http).SubmitBatchAsync<House>(requests);
        job = JsonSerializer.Deserialize<BatchJob>(JsonSerializer.Serialize(job))!;
        // Reading an existing paid job must not submit new inference.
        var resumed = new HerrickAI(settings, http) { CanUse = _ => false };
        Assert.True(!(await resumed.GetBatchStatusAsync(job)).IsCompleted && submissions == 1,
            name + " returns a serializable batch handle and reads status without resubmitting");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => resumed.GetBatchResultsAsync<House>(job));
        Assert.True(downloads == 0, name + " pending jobs do not download results");
        complete = true;
        var results = await resumed.GetBatchResultsAsync<House>(job);
        Assert.True(results.Select(r => r.Id).SequenceEqual(["a", "b", "c"]) &&
            results[0].Error?.StartsWith("schema mismatch: ", StringComparison.Ordinal) == true && results[1].Response?.Data.Color == "blue" &&
            results[1].Response?.Usage?.TotalTokens == 14 && results[2].Error != null && submissions == 1,
            name + " maps partial results by input ID, validates types and reports tokens without retrying");
        var raw = await resumed.GetBatchResultsAsync(job);
        Assert.True(raw[1].Response?.Text.Contains("blue") == true && submissions == 1,
            name + " can retrieve text results without any new inference");
        Assert.True(File.ReadAllLines(resumed.LogPath!).All(l => !l.Contains("PRIVATE-BATCH-PROMPT") && !l.Contains("AQID")),
            name + " batch logs exclude prompt and image content");
        var calls = stub.Calls;
        await Assert.ThrowsAnyAsync<ArgumentException>(() => resumed.GetBatchResultsAsync<Neighborhood>(job));
        Assert.True(stub.Calls == calls, "Wrong batch output type is rejected before network access");
    }

    [Fact]
    public async Task ARejectedBatchTriesTheNextBatchApi()
    {
        var requests = await Requests();
        var rejected = new Stub((req, _) => req.RequestUri!.Host == "api.openai.com" ?
            req.RequestUri.AbsolutePath == "/v1/files" ? Ok("""{"id":"file_input"}""") : new(HttpStatusCode.TooManyRequests) :
            Ok("""{"id":"claude_accepted"}"""));
        using var http = new HttpClient(rejected);
        var fallback = await new HerrickAI(new() { OpenAI = Api(), Claude = Api() }, http).SubmitBatchAsync(requests);
        Assert.True(fallback.Provider == "claude" && rejected.Calls == 3,
            "A confirmed batch rejection tries the next configured native batch API");
    }

    [Theory]
    [InlineData("network")]
    [InlineData("server")]
    [InlineData("missing-id")]
    public async Task AnUncertainSubmissionStopsRatherThanPayTwice(string error)
    {
        var requests = await Requests();
        var ambiguous = new Stub((req, _) =>
        {
            if (req.RequestUri!.Host != "api.openai.com") throw new Exception("Must not resubmit to another provider");
            if (req.RequestUri.AbsolutePath == "/v1/files") return Ok("""{"id":"file_input"}""");
            if (error == "network") throw new HttpRequestException("Connection lost");
            return error == "server" ? new(HttpStatusCode.InternalServerError) : Ok("{}");
        });
        using var http = new HttpClient(ambiguous);
        var e = await Assert.ThrowsAnyAsync<BatchSubmissionException>(() =>
            new HerrickAI(new() { OpenAI = Api(), Claude = Api() }, http).SubmitBatchAsync(requests));
        Assert.True(ambiguous.Calls == 2 && e.Provider == "openai" && e.InputFileId == "file_input",
            "Uncertain " + error + " acceptance stops failover to avoid duplicate paid jobs");
    }

    [Fact]
    public async Task BadBatchesAreRefusedBeforeSending()
    {
        var requests = await Requests();
        var never = new Stub((_, _) => throw new Exception("Unexpected network request"));
        using var http = new HttpClient(never);
        var disallowed = new HerrickAI(new() { OpenAI = Api(false) }, http);
        var disallowedJob = await disallowed.SubmitBatchAsync(requests);
        Assert.True(disallowedJob.IsIndividual &&
            (await disallowed.GetBatchResultsAsync(disallowedJob)).All(r => r.Response == null && r.Error != null),
            "Individual fallback keeps to allowPayAsYouGo and reports unavailable items without inference");
        var client = new HerrickAI(new() { OpenAI = Api() }, http);
        foreach (var bad in new[] { Array.Empty<BatchRequest>(), [requests[0], requests[0]],
            Enumerable.Range(0, 1001).Select(i => new BatchRequest(i.ToString(), "prompt")).ToArray() })
            await Assert.ThrowsAnyAsync<ArgumentException>(() => client.SubmitBatchAsync(bad));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            client.SubmitBatchAsync([new BatchRequest("large", new string('x', 16 * 1024 * 1024 + 1))]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SubmitBatchAsync(requests, new CancellationToken(true)));
        Assert.True(never.Calls == 0,
            "Invalid batch counts, duplicate IDs, oversized input and a cancelled submission send nothing");
    }

    [Fact]
    public async Task GeminiStatesAndKeyedResultsAreRead()
    {
        var stub = new Stub((_, _) => Ok("""
            {"name":"batches/test","state":"BATCH_STATE_SUCCEEDED","output":{"inlinedResponses":{"inlinedResponses":[
              {"metadata":{"key":"b"},"response":{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"B"}]}}]}},
              {"metadata":{"key":"a"},"response":{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"A"}]}}]}}
            ]}}}
            """));
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { Gemini = Api() }, http);
        var job = new BatchJob("gemini", "batches/test", "test-model", ["a", "b"]);
        Assert.True((await client.GetBatchStatusAsync(job)).IsCompleted &&
            (await client.GetBatchResultsAsync(job))[0].Response?.Text == "A",
            "Gemini native resource states and keyed out-of-order results are supported");
    }

    [Fact]
    public async Task ABatchHasItsOwnAllowance()
    {
        var requests = await Requests();
        var stub = new Stub((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/responses")
            {
                var response = Ok(Good);
                response.Headers.Add("x-ratelimit-remaining-tokens", "0");
                response.Headers.Add("x-ratelimit-reset-tokens", "10m");
                return response;
            }
            return Ok(req.RequestUri.AbsolutePath == "/v1/files" ? """{"id":"file_input"}""" : """{"id":"batch_test"}""");
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { OpenAI = Api() }, http);
        await client.QueryAsync("regular request");
        Assert.True((await client.SubmitBatchAsync(requests)).Id == "batch_test",
            "Native batch uses its own allowance rather than realtime token exhaustion");
    }

    [Fact]
    public async Task WithoutABatchApiPromptsRunOneAtATime()
    {
        var requests = await Requests();
        var grokCalls = 0;
        var localCalls = 0;
        var stub = new Stub((req, body) =>
        {
            if (req.RequestUri!.Host == "api.x.ai")
            {
                grokCalls++;
                return new(HttpStatusCode.TooManyRequests);
            }
            if (!req.RequestUri.IsLoopback || req.RequestUri.AbsolutePath != "/api/chat")
                throw new Exception("Only configured individual routes may run");
            localCalls++;
            var sent = JsonNode.Parse(body)!;
            if (sent["format"]?["properties"]?["color"] == null || localCalls == 1 && !body.Contains("AQID"))
                throw new Exception("Individual fallback must forward typed schemas and images");
            return Ok(localCalls == 2 ?
                """{"done":true,"message":{"content":"{}"}}""" :
                """{"done":true,"message":{"content":"```json\n{color:'blue',}\n```"},"prompt_eval_count":10,"eval_count":4}""");
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new()
        {
            Ollama = new("local-model"), Grok = Api(),
            LogToFile = true, LogDirectory = Path.Combine(Folder, "batch-individual")
        }, http);
        var job = await client.SubmitBatchAsync<House>(requests);
        Assert.True(job.IsIndividual && (await client.GetBatchStatusAsync(job)).IsCompleted &&
            grokCalls == 1 && localCalls == 3,
            "Without native batches, items run one at a time through the connections, in their order");
        job = JsonSerializer.Deserialize<BatchJob>(JsonSerializer.Serialize(job))!;
        var results = await client.GetBatchResultsAsync<House>(job);
        Assert.True(results.Select(r => r.Id).SequenceEqual(["a", "b", "c"]) &&
            results[0].Response?.Data.Color == "blue" && results[0].Response?.Usage?.TotalTokens == 14 &&
            results[1].Error != null && results[2].Response?.Data.Color == "blue" &&
            results[0].Response?.Attempts is [{ Id: "ollama", Status: "ok" }],
            "Individual batch results preserve IDs, validation, JSON repair, attempts, usage and partial errors");
        var calls = stub.Calls;
        Assert.True((await client.GetBatchResultsAsync(job))[0].Response?.Provider == "ollama" && stub.Calls == calls,
            "Repeated individual result retrieval uses the client cache without sending requests");
        Assert.True(File.ReadAllText(client.LogPath!).Contains("batch-fallback") &&
            !File.ReadAllText(client.LogPath!).Contains("PRIVATE-BATCH-PROMPT"),
            "Logs identify individual batch fallback without prompt contents");
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.GetBatchResultsAsync<Neighborhood>(job));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => client.GetBatchResultsAsync(job with { RequestIds = ["changed"] }));
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            new HerrickAI(new() { Grok = Api() }, http).GetBatchStatusAsync(job));
        Assert.True(error.Message.Contains("client that submitted") && stub.Calls == calls,
            "Individual jobs reject wrong types and handles locally, and clearly need their original client");
    }

    [Fact]
    public async Task ARejectedBatchFallsBackToSingleRequests()
    {
        var requests = await Requests();
        var stub = new Stub((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/files" => Ok("""{"id":"file_input"}"""),
            "/v1/batches" => new(HttpStatusCode.TooManyRequests),
            "/v1/responses" => Ok(Good),
            _ => throw new Exception("Unexpected native fallback request")
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new() { OpenAI = Api() }, http);
        var job = await client.SubmitBatchAsync(requests);
        Assert.True(job.IsIndividual && (await client.GetBatchResultsAsync(job)).All(r => r.Response?.Text == "hello") &&
            stub.Calls == 5, "Confirmed native rejection falls back to normal inference when no batch API accepts");
    }

    [Fact]
    public async Task ACliOnlySetupRunsBatchesOneAtATime()
    {
        var requests = await Requests();
        var cli = new HerrickAI(new() { Gemini = Cli() });
        var job = await cli.SubmitBatchAsync<House>(requests.Select(r => r with { Images = null }));
        Assert.True(job.IsIndividual && (await cli.GetBatchResultsAsync<House>(job)).All(r => r.Response?.Data.Color == "blue"),
            "A CLI-only configuration supports batch requests through independent individual calls");
    }

    [Fact]
    public async Task CancellingStopsTheRemainingPrompts()
    {
        var requests = await Requests();
        using var cancel = new CancellationTokenSource();
        var stub = new Stub((_, _) => { cancel.Cancel(); return Ok(Good); });
        using var http = new HttpClient(stub);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new HerrickAI(new() { Grok = Api() }, http).SubmitBatchAsync(requests, cancel.Token));
        Assert.True(stub.Calls == 1, "Cancellation stops remaining individual batch items");
    }
}
