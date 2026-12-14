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
        foreach (var settings in new[] { new Settings { Grok = Api() }, new Settings { OpenAI = Api("metered") } })
        {
            try { await new HerrickAI(settings, neverHttp).SubmitBatchAsync(requests); throw new Exception("Expected no batch route"); }
            catch (UnavailableException e)
            {
                Check(e.Message.Contains("Individual requests were not sent") && never.Calls == 0,
                    "Unsupported providers and billing permissions cannot trigger individual inference");
            }
        }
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
}
