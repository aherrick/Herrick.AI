using System.Net;

namespace Herrick.AI.Tests;

/// <summary>
/// With batch on, each prompt goes to its API's batch service as a batch of one, at half the price, and the client
/// waits for the answer.
/// </summary>
public class BatchTests : OfflineTest
{
    /// <summary>An API with batch on, and a price of $2 in and $10 out per million tokens, which a batch pays half of.</summary>
    static ProviderSettings Batch() =>
        new("test-model", "low", Api: [new(Var(Key), Batch: true)], Price: new(Input: 2, Output: 10));

    /// <summary>A clock whose waits end at once, so a batch is checked on again without waiting a minute.</summary>
    sealed class NoWait : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Done();
        }

        sealed class Done : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>What a batch service was sent.</summary>
    sealed class Sent
    {
        public int Batches;
        public int Checks;
        public string Request = "";
    }

    /// <summary>
    /// A provider's batch service. It takes a batch, says it ended when asked, unless <paramref name="check"/> answers
    /// that check first, and gives back this row of results, written as the provider writes one. Asking the API itself
    /// fails the test.
    /// </summary>
    static Stub Service(string name, string row, Sent sent, Func<int, HttpResponseMessage?>? check = null) =>
        new((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path is "/v1/messages/batches/b1" or "/v1/batches/b1" or "/v1beta/batches/b1" &&
                check?.Invoke(++sent.Checks) is { } early)
                return early;
            switch (path)
            {
                // OpenAI's request goes in a file, uploaded first, that the batch is made from.
                case "/v1/files":
                    sent.Request = body;
                    return Ok("""{"id":"file_in"}""");
                case "/v1/batches":
                    sent.Batches++;
                    return body.Contains("file_in") ? Ok("""{"id":"b1"}""") : throw new Exception("Make the batch from the file");
                case "/v1/messages/batches" or "/v1beta/models/test-model:batchGenerateContent":
                    sent.Request = body;
                    sent.Batches++;
                    return Ok(name == "gemini" ? """{"name":"batches/b1"}""" : """{"id":"b1"}""");
                case "/v1/messages/batches/b1":
                    return Ok("""{"id":"b1","processing_status":"ended"}""");
                case "/v1/messages/batches/b1/results":
                    return Ok(row);
                case "/v1/batches/b1":
                    return Ok("""{"id":"b1","status":"completed","output_file_id":"out","error_file_id":"err"}""");
                // An answer is in OpenAI's output file, and why there is none in its error file.
                case "/v1/files/out/content" or "/v1/files/err/content":
                    return Ok(path.Contains("/out/") == row.Contains("\"status_code\":200") ? row : "");
                // Gemini answers inside the batch.
                case "/v1beta/batches/b1":
                    return Ok("""{"name":"batches/b1","done":true,"metadata":{"state":"BATCH_STATE_SUCCEEDED"},"response":{"inlinedResponses":{"inlinedResponses":[""" +
                        row + "]}}}");
                default:
                    throw new Exception("Only the batch service may be asked, not " + path);
            }
        });

    /// <summary>An answer of {"color":"blue"}, with 10 tokens in and 4 out, as each batch service gives one back.</summary>
    static string Answer(string name) => name switch
    {
        "claude" => """{"custom_id":"prompt","result":{"type":"succeeded","message":{"model":"reported","stop_reason":"tool_use","content":[{"type":"tool_use","id":"t1","name":"answer","input":{"color":"blue"}}],"usage":{"input_tokens":10,"output_tokens":4}}}}""",
        "openai" => """{"custom_id":"prompt","response":{"status_code":200,"body":{"status":"completed","model":"reported","output":[{"type":"message","content":[{"type":"output_text","text":"{\"color\":\"blue\"}"}]}],"usage":{"input_tokens":10,"output_tokens":4}}},"error":null}""",
        _ => """{"metadata":{"key":"prompt"},"response":{"modelVersion":"reported","candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"color\":\"blue\"}"}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":4}}}"""
    };

    /// <summary>Settings with this provider alone, which log to the test's folder.</summary>
    Settings With(string name, ProviderSettings provider) => name switch
    {
        "claude" => new() { Claude = provider, LogToFile = true, LogDirectory = Folder },
        "openai" => new() { OpenAI = provider, LogToFile = true, LogDirectory = Folder },
        _ => new() { Gemini = provider, LogToFile = true, LogDirectory = Folder }
    };

    [Theory]
    [InlineData("claude")]
    [InlineData("openai")]
    [InlineData("gemini")]
    public async Task EachPromptIsABatchOfOneAtHalfThePrice(string name)
    {
        var image = Path.Combine(Folder, "house.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var sent = new Sent();
        using var http = new HttpClient(Service(name, Answer(name), sent));
        var client = new HerrickAI(With(name, Batch()), http);
        var house = await client.QueryAsync<House>("PRIVATE-BATCH-PROMPT", [image]);
        // 10 tokens in at $2 a million, and 4 out at $10, at half price.
        Assert.True(house.Data.Color == "blue" && house.Usage is { InputTokens: 10, OutputTokens: 4, CostUsd: 0.00003m } &&
            house.Attempts is [{ Status: "ok", Mode: "api", PayAsYouGo: true }] && sent.Batches == 1,
            name + " sends a prompt as a batch of one, reads its typed answer, and counts half the price");
        Assert.True(sent.Request.Contains("PRIVATE-BATCH-PROMPT") && sent.Request.Contains("AQID") &&
            !sent.Request.Contains("\"stream\""), name + " puts the whole request in the batch, which can't stream");
        Assert.True(File.ReadAllLines(client.LogPath!).All(l => !l.Contains("PRIVATE-BATCH-PROMPT") && !l.Contains("AQID")),
            name + " logs neither the prompt nor its image");
    }

    [Fact]
    public async Task ABatchIsCheckedOnUntilItEnds()
    {
        var sent = new Sent();
        var row = """{"custom_id":"prompt","result":{"type":"succeeded","message":{"stop_reason":"end_turn","content":[{"type":"text","text":"hello"}]}}}""";
        // Still running, then a busy service, then a dropped connection, and then it has ended.
        using var http = new HttpClient(Service("claude", row, sent, check => check switch
        {
            1 => Ok("""{"id":"b1","processing_status":"in_progress"}"""),
            2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            3 => throw new HttpRequestException("The connection dropped"),
            _ => null
        }));
        var client = new HerrickAI(new() { Claude = Batch() }, http) { Clock = new NoWait() };
        var pieces = new List<string>();
        await foreach (var piece in client.StreamAsync("hello")) pieces.Add(piece);
        Assert.True(pieces is ["hello"] && sent.Checks == 4 && sent.Batches == 1 && !sent.Request.Contains("\"stream\""),
            "A batch is checked on until it ends, through a busy service and a dropped connection, and answers whole");
    }

    [Fact]
    public async Task ATurnedDownBatchMovesOnToTheNextConnection()
    {
        var stub = new Stub((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/messages/batches" => new(HttpStatusCode.TooManyRequests),
            "/v1/responses" => Ok(Good),
            var path => throw new Exception("Unexpected request to " + path)
        });
        using var http = new HttpClient(stub);
        var result = await new HerrickAI(new() { Claude = Batch(), OpenAI = Api() }, http).QueryAsync("hello");
        Assert.True(result.Attempts is [{ Id: "claude-api", Status: "HTTP 429", RetryAt: not null }, { Id: "openai-api", Status: "ok" }],
            "A batch service that turns a batch down fails like any API, so the next connection answers");
    }

    [Theory]
    [InlineData("claude", """{"custom_id":"prompt","result":{"type":"errored","error":{"type":"error","error":{"type":"invalid_request_error","message":"Too\n many images"}}}}""", "batch errored: Too many images")]
    [InlineData("claude", """{"custom_id":"prompt","result":{"type":"expired"}}""", "batch expired")]
    [InlineData("openai", """{"custom_id":"prompt","response":{"status_code":400,"body":{"error":{"message":"Too\n many images"}}},"error":null}""", "batch HTTP 400: Too many images")]
    [InlineData("openai", """{"custom_id":"prompt","response":null,"error":{"code":"batch_expired","message":"Not done in time."}}""", "batch batch_expired: Not done in time.")]
    [InlineData("gemini", """{"metadata":{"key":"prompt"},"error":{"code":400,"message":"Too\n many images","status":"INVALID_ARGUMENT"}}""", "batch INVALID_ARGUMENT: Too many images")]
    public async Task ARequestABatchDidntAnswerFails(string name, string row, string status)
    {
        var sent = new Sent();
        using var http = new HttpClient(Service(name, row, sent));
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => new HerrickAI(With(name, Batch()), http).QueryAsync("hello"));
        Assert.True(e.Attempts is [{ Skipped: false } attempt] && attempt.Status == status && sent.Batches == 1,
            $"{name} says why a request in a batch has no answer: {e.Message}");
    }

    [Fact]
    public async Task ABatchKeepsToItsBudget()
    {
        var sent = new Sent();
        using var http = new HttpClient(Service("claude", Answer("claude"), sent));
        var budgeted = Batch() with { Api = [Batch().Api![0] with { MonthlyBudget = 5 }] };
        var spent = 4.99m;
        var client = new HerrickAI(new() { Claude = budgeted }, http) { SpentThisMonth = _ => spent };
        var answered = await client.QueryAsync<House>("hello");
        spent = 5;
        var e = await Assert.ThrowsAnyAsync<UnavailableException>(() => client.QueryAsync<House>("hello"));
        Assert.True(answered.Data.Color == "blue" && e.Attempts is [{ Status: "monthly budget reached", Skipped: true }] &&
            sent.Batches == 1, "A batch answers while its budget lasts, as any prompt does, and waits once it's spent");
    }
}
