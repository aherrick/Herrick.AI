using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI;

static partial class Checks
{
    static async Task CheckBatches(string folder)
    {
        var image = Path.Combine(folder, "batch.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        BatchRequest[] requests =
        [
            new("a", "PRIVATE-BATCH-PROMPT a", [image]),
            new("b", "PRIVATE-BATCH-PROMPT b"),
            new("c", "PRIVATE-BATCH-PROMPT c")
        ];
        foreach (var name in new[] { "openai", "claude", "gemini" })
        {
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
            var settings = name switch
            {
                "openai" => new Settings { OpenAI = Api(), LogToFile = true, LogDirectory = Path.Combine(folder, "batch-openai") },
                "claude" => new Settings { Claude = Api(), LogToFile = true, LogDirectory = Path.Combine(folder, "batch-claude") },
                _ => new Settings { Gemini = Api(), LogToFile = true, LogDirectory = Path.Combine(folder, "batch-gemini") }
            };
            var client = new HerrickAI(settings, http);
            var job = await client.SubmitBatchAsync<House>(requests);
            job = JsonSerializer.Deserialize<BatchJob>(JsonSerializer.Serialize(job))!;
            var resumed = new HerrickAI(settings, http);
            resumed.CanUse = _ => false; // Reading an existing paid job must not submit new inference.
            Check(!(await resumed.GetBatchStatusAsync(job)).IsCompleted && submissions == 1,
                name + " returns a serializable batch handle and reads status without resubmitting");
            try { await resumed.GetBatchResultsAsync<House>(job); throw new Exception("Expected pending job"); }
            catch (InvalidOperationException) { Check(downloads == 0, name + " pending jobs do not download results"); }
            complete = true;
            var results = await resumed.GetBatchResultsAsync<House>(job);
            Check(results.Select(r => r.Id).SequenceEqual(["a", "b", "c"]) &&
                results[0].Error == "schema mismatch" && results[1].Response?.Data.Color == "blue" &&
                results[1].Response?.Usage?.TotalTokens == 14 && results[2].Error != null && submissions == 1,
                name + " maps partial results by input ID, validates types and reports tokens without retrying");
            var raw = await resumed.GetBatchResultsAsync(job);
            Check(raw[1].Response?.Text.Contains("blue") == true && submissions == 1,
                name + " can retrieve text results without any new inference");
            Check(File.ReadAllLines(resumed.LogPath!).All(l => !l.Contains("PRIVATE-BATCH-PROMPT") && !l.Contains("AQID")),
                name + " batch logs exclude prompt and image content");
            var calls = stub.Calls;
            try { await resumed.GetBatchResultsAsync<Neighborhood>(job); throw new Exception("Expected wrong type"); }
            catch (ArgumentException) { Check(stub.Calls == calls, "Wrong batch output type is rejected before network access"); }
        }

        var rejected = new Stub((req, _) => req.RequestUri!.Host == "api.openai.com" ?
            req.RequestUri.AbsolutePath == "/v1/files" ? Ok("""{"id":"file_input"}""") : new(HttpStatusCode.TooManyRequests) :
            Ok("""{"id":"claude_accepted"}"""));
        using var rejectedHttp = new HttpClient(rejected);
        var fallback = await new HerrickAI(new() { OpenAI = Api(), Claude = Api() }, rejectedHttp).SubmitBatchAsync(requests);
        Check(fallback.Provider == "claude" && rejected.Calls == 3,
            "A confirmed batch rejection tries the next configured native batch API");

        foreach (var error in new[] { "network", "server", "missing-id" })
        {
            var ambiguous = new Stub((req, _) =>
            {
                if (req.RequestUri!.Host != "api.openai.com") throw new Exception("Must not resubmit to another provider");
                if (req.RequestUri.AbsolutePath == "/v1/files") return Ok("""{"id":"file_input"}""");
                if (error == "network") throw new HttpRequestException("Connection lost");
                return error == "server" ? new(HttpStatusCode.InternalServerError) : Ok("{}");
            });
            using var http = new HttpClient(ambiguous);
            try
            {
                await new HerrickAI(new() { OpenAI = Api(), Claude = Api() }, http).SubmitBatchAsync(requests);
                throw new Exception("Expected uncertain submission");
            }
            catch (BatchSubmissionException e)
            {
                Check(ambiguous.Calls == 2 && e.Provider == "openai" && e.InputFileId == "file_input",
                    "Uncertain " + error + " acceptance stops failover to avoid duplicate paid jobs");
            }
        }
        var never = new Stub((_, _) => throw new Exception("Unexpected network request"));
        using var neverHttp = new HttpClient(never);
        var disallowed = new HerrickAI(new() { OpenAI = Api(metered: true) }, neverHttp);
        var disallowedJob = await disallowed.SubmitBatchAsync(requests);
        Check(disallowedJob.IsIndividual &&
            (await disallowed.GetBatchResultsAsync(disallowedJob)).All(r => r.Response == null && r.Error != null) && never.Calls == 0,
            "Individual fallback preserves billing permissions and reports unavailable items without inference");
        await CheckIndividualBatches(folder, requests);
        foreach (var bad in new[] { Array.Empty<BatchRequest>(), new[] { requests[0], requests[0] },
            Enumerable.Range(0, 1001).Select(i => new BatchRequest(i.ToString(), "prompt")).ToArray() })
        {
            try { await new HerrickAI(new() { OpenAI = Api() }, neverHttp).SubmitBatchAsync(bad); throw new Exception("Expected invalid input"); }
            catch (ArgumentException) { Check(never.Calls == 0, "Invalid batch counts and duplicate IDs are rejected locally"); }
        }
        try
        {
            await new HerrickAI(new() { OpenAI = Api() }, neverHttp).SubmitBatchAsync(
                [new BatchRequest("large", new string('x', 16 * 1024 * 1024 + 1))]);
            throw new Exception("Expected input limit");
        }
        catch (ArgumentException) { Check(never.Calls == 0, "V1 encoded input limits reject oversized work before upload"); }
        try
        {
            await new HerrickAI(new() { OpenAI = Api() }, neverHttp).SubmitBatchAsync(requests, new CancellationToken(true));
            throw new Exception("Expected cancellation");
        }
        catch (OperationCanceledException) { Check(never.Calls == 0, "Cancelled batch submission sends nothing"); }
        var geminiState = new Stub((_, _) => Ok("""
            {"name":"batches/test","state":"BATCH_STATE_SUCCEEDED","output":{"inlinedResponses":{"inlinedResponses":[
              {"metadata":{"key":"b"},"response":{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"B"}]}}]}},
              {"metadata":{"key":"a"},"response":{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"A"}]}}]}}
            ]}}}
            """));
        using var geminiHttp = new HttpClient(geminiState);
        var geminiClient = new HerrickAI(new() { Gemini = Api() }, geminiHttp);
        var geminiJob = new BatchJob("gemini", "batches/test", "test-model", ["a", "b"]);
        Check((await geminiClient.GetBatchStatusAsync(geminiJob)).IsCompleted &&
            (await geminiClient.GetBatchResultsAsync(geminiJob))[0].Response?.Text == "A",
            "Gemini native resource states and keyed out-of-order results are supported");
        var quotaStub = new Stub((req, _) =>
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
        using var quotaHttp = new HttpClient(quotaStub);
        var quotaClient = new HerrickAI(new() { OpenAI = Api() }, quotaHttp);
        await quotaClient.QueryAsync("regular request");
        Check((await quotaClient.SubmitBatchAsync(requests)).Id == "batch_test",
            "Native batch uses its own allowance rather than realtime token exhaustion");
    }

    static async Task CheckIndividualBatches(string folder, BatchRequest[] requests)
    {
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
            if (sent["format"]?["properties"]?["color"] == null ||
                localCalls == 1 && !body.Contains("AQID"))
                throw new Exception("Individual fallback must forward typed schemas and images");
            return Ok(localCalls == 2 ?
                """{"done":true,"message":{"content":"{}"}}""" :
                """{"done":true,"message":{"content":"```json\n{color:'blue',}\n```"},"prompt_eval_count":10,"eval_count":4}""");
        });
        using var http = new HttpClient(stub);
        var client = new HerrickAI(new()
        {
            Grok = Api(), Ollama = new("local-model", Local: new()),
            LogToFile = true, LogDirectory = Path.Combine(folder, "batch-individual")
        }, http);
        var job = await client.SubmitBatchAsync<House>(requests);
        Check(job.IsIndividual && (await client.GetBatchStatusAsync(job)).IsCompleted &&
            grokCalls == 1 && localCalls == 3,
            "Without native batches, items run individually in configured order with shared cooldowns");
        job = JsonSerializer.Deserialize<BatchJob>(JsonSerializer.Serialize(job))!;
        var results = await client.GetBatchResultsAsync<House>(job);
        Check(results.Select(r => r.Id).SequenceEqual(["a", "b", "c"]) &&
            results[0].Response?.Data.Color == "blue" && results[0].Response?.Usage?.TotalTokens == 14 &&
            results[1].Error != null && results[2].Response?.Data.Color == "blue" &&
            results[0].Response?.Attempts[0].Status == "HTTP 429",
            "Individual batch results preserve IDs, validation, JSON repair, attempts, usage and partial errors");
        var calls = stub.Calls;
        Check((await client.GetBatchResultsAsync(job))[0].Response?.Provider == "ollama" && stub.Calls == calls,
            "Repeated individual result retrieval uses the client cache without sending requests");
        Check(File.ReadAllText(client.LogPath!).Contains("batch-fallback") &&
            !File.ReadAllText(client.LogPath!).Contains("PRIVATE-BATCH-PROMPT"),
            "Logs identify individual batch fallback without prompt contents");
        try { await client.GetBatchResultsAsync<Neighborhood>(job); throw new Exception("Expected wrong type"); }
        catch (ArgumentException) { Check(stub.Calls == calls, "Individual jobs reject incorrect output types locally"); }
        try { await client.GetBatchResultsAsync(job with { RequestIds = ["changed"] }); throw new Exception("Expected invalid handle"); }
        catch (ArgumentException) { Check(stub.Calls == calls, "Individual handles must match the stored request IDs"); }
        try
        {
            await new HerrickAI(new() { Grok = Api() }, http).GetBatchStatusAsync(job);
            throw new Exception("Expected missing local job");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message.Contains("client that submitted") && stub.Calls == calls,
                "Individual jobs clearly require their original client instance");
        }

        var rejected = new Stub((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/files" => Ok("""{"id":"file_input"}"""),
            "/v1/batches" => new(HttpStatusCode.TooManyRequests),
            "/v1/responses" => Ok(Good),
            _ => throw new Exception("Unexpected native fallback request")
        });
        using var rejectedHttp = new HttpClient(rejected);
        var rejectedClient = new HerrickAI(new() { OpenAI = Api() }, rejectedHttp);
        var rejectedJob = await rejectedClient.SubmitBatchAsync(requests);
        Check(rejectedJob.IsIndividual && (await rejectedClient.GetBatchResultsAsync(rejectedJob))
            .All(r => r.Response?.Text == "hello") && rejected.Calls == 5,
            "Confirmed native rejection falls back to normal inference when no batch API accepts");

        var cli = new HerrickAI(new() { Gemini = Cli() });
        var cliJob = await cli.SubmitBatchAsync<House>(requests.Select(r => r with { Images = null }));
        Check(cliJob.IsIndividual && (await cli.GetBatchResultsAsync<House>(cliJob))
            .All(r => r.Response?.Data.Color == "blue"),
            "A CLI-only configuration supports batch requests through independent individual calls");

        using var cancel = new CancellationTokenSource();
        var cancelling = new Stub((_, _) => { cancel.Cancel(); return Ok(Good); });
        using var cancelHttp = new HttpClient(cancelling);
        try
        {
            await new HerrickAI(new() { Grok = Api() }, cancelHttp).SubmitBatchAsync(requests, cancel.Token);
            throw new Exception("Expected cancellation");
        }
        catch (OperationCanceledException)
        {
            Check(cancelling.Calls == 1, "Cancellation stops remaining individual batch items");
        }
    }
}
