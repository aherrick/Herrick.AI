using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Herrick.AI.Tests;

/// <summary>Answers read as they are written: each API's stream, failover before the first piece, and the Desktop's.</summary>
public class StreamingTests : OfflineTest
{
    // Server-sent events, one per object, as the APIs send them.
    static string Events(params object[] events) =>
        string.Concat(events.Select(e => $"event: message\ndata: {JsonSerializer.Serialize(e)}\n\n")) + "data: [DONE]\n\n";

    static async Task<(List<string> Pieces, Result Result)> ReadAsync(ResultStream answer)
    {
        var pieces = new List<string>();
        await foreach (var piece in answer) pieces.Add(piece);
        return (pieces, answer.Result);
    }

    /// <summary>A response body the test writes as it goes, so it can see what arrives before the answer is finished.</summary>
    sealed class LiveBody : Stream
    {
        readonly Channel<byte[]> parts = Channel.CreateUnbounded<byte[]>();
        byte[] current = [];
        int offset;

        public void Send(string text) => parts.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public void End() => parts.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (offset == current.Length)
            {
                if (!await parts.Reader.WaitToReadAsync(ct)) return 0;
                if (parts.Reader.TryRead(out var next)) (current, offset) = (next, 0);
            }
            var count = Math.Min(buffer.Length, current.Length - offset);
            current.AsMemory(offset, count).CopyTo(buffer);
            offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TheFirstPieceArrivesBeforeTheAnswerIsFinished()
    {
        var body = new LiveBody();
        JsonNode? sent = null;
        using var http = new HttpClient(new Stub((_, request) =>
        {
            sent = JsonNode.Parse(request);
            return new(HttpStatusCode.OK) { Content = new StreamContent(body) };
        }));
        var answer = new HerrickAI(new() { OpenAI = Api() }, http).StreamAsync("Say hello.");
        await using var pieces = answer.GetAsyncEnumerator();
        body.Send(Events(new { type = "response.output_text.delta", delta = "hel" }));
        Assert.True(await pieces.MoveNextAsync() && pieces.Current == "hel" && (bool?)sent?["stream"] == true,
            "A stream is asked for, and its first piece is read while the rest is still to come");
        body.Send(Events(new { type = "response.output_text.delta", delta = "lo" },
            new { type = "response.completed", response = JsonNode.Parse(Good) }));
        body.End();
        Assert.True(await pieces.MoveNextAsync() && pieces.Current == "lo" && !await pieces.MoveNextAsync() &&
            answer.Result is { Text: "hello", Model: "reported", Usage: { InputTokens: 10, OutputTokens: 4 } },
            "Once the last piece is read, the result has the whole answer and its usage");
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("gemini")]
    [InlineData("azureFoundry")]
    [InlineData("openaiCompatible")]
    [InlineData("ollama")]
    public async Task EachApiStreamsItsAnswer(string provider)
    {
        string? url = null;
        JsonNode? sent = null;
        var stream = provider switch
        {
            "claude" => Events(
                new { type = "message_start", message = new { model = "reported", content = Array.Empty<object>(),
                    stop_reason = (string?)null, usage = new { input_tokens = 7, cache_read_input_tokens = 3, output_tokens = 1 } } },
                new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "Hmm." } },
                new { type = "content_block_delta", index = 1, delta = new { type = "text_delta", text = "hel" } },
                new { type = "ping" },
                new { type = "content_block_delta", index = 1, delta = new { type = "text_delta", text = "lo" } },
                new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 4 } },
                new { type = "message_stop" }),
            "gemini" => Events(
                new { candidates = new[] { new { content = new { parts = new object[] { new { text = "Hmm.", thought = true } } } } } },
                new { candidates = new[] { new { content = new { parts = new[] { new { text = "hel" } } } } } },
                new { candidates = new[] { new { content = new { parts = new[] { new { text = "lo" } } }, finishReason = "STOP" } },
                    usageMetadata = new { promptTokenCount = 10, candidatesTokenCount = 4 }, modelVersion = "reported" }),
            "azureFoundry" or "openaiCompatible" => Events(
                new { choices = Array.Empty<object>(), prompt_filter_results = Array.Empty<object>() },
                new { model = "reported", choices = new[] { new { index = 0, delta = new { role = "assistant", content = "" }, finish_reason = (string?)null } } },
                new { model = "reported", choices = new[] { new { index = 0, delta = new { content = "hel" }, finish_reason = (string?)null } } },
                new { model = "reported", choices = new[] { new { index = 0, delta = new { content = "lo" }, finish_reason = (string?)"stop" } } },
                new { model = "reported", choices = Array.Empty<object>(), usage = new { prompt_tokens = 10, completion_tokens = 4 } }),
            _ => string.Join("\n", new object[]
            {
                new { model = "reported", message = new { role = "assistant", content = "hel" }, done = false },
                new { model = "reported", message = new { role = "assistant", content = "lo" }, done = false },
                new { model = "reported", message = new { role = "assistant", content = "" }, done = true, done_reason = "stop",
                    prompt_eval_count = 10, eval_count = 4 }
            }.Select(line => JsonSerializer.Serialize(line))) + "\n"
        };
        using var http = new HttpClient(new Stub((req, body) =>
        {
            (url, sent) = (req.RequestUri!.ToString(), JsonNode.Parse(body));
            return Ok(stream);
        }));
        var settings = provider switch
        {
            "claude" => new Settings { Claude = Api() },
            "gemini" => new Settings { Gemini = Api() },
            "azureFoundry" => new Settings { AzureFoundry = Api(endpoint: Var(Url)) },
            "openaiCompatible" => new Settings { OpenAICompatible = Api(endpoint: "https://stub.invalid/v1") },
            _ => new Settings { Ollama = new("test-model") }
        };
        var (pieces, result) = await ReadAsync(new HerrickAI(settings, http).StreamAsync("Say hello."));
        Assert.True(pieces is ["hel", "lo"] && result.Text == "hello" && result.Model == "reported" &&
            result.Usage is { InputTokens: 10, OutputTokens: 4 }, provider + " streams its answer's text, and its usage at the end");
        Assert.True(provider switch
        {
            "gemini" => url!.EndsWith(":streamGenerateContent?alt=sse"),
            "azureFoundry" or "openaiCompatible" =>
                (bool?)sent!["stream"] == true && (bool?)sent["stream_options"]?["include_usage"] == true,
            _ => (bool?)sent!["stream"] == true
        }, provider + " is asked for a stream");
    }

    [Fact]
    public async Task AFailureBeforeTheFirstPieceFallsBack()
    {
        using var http = new HttpClient(new Stub((req, _) => req.RequestUri!.Host == "api.openai.com"
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : Ok(Events(new { type = "response.output_text.delta", delta = "hello" },
                new { type = "response.completed", response = JsonNode.Parse(Good) }))));
        var (pieces, result) = await ReadAsync(new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http).StreamAsync("hi"));
        Assert.True(pieces is ["hello"] && result.Provider == "grok" && result.Attempts is [{ Status: "HTTP 500" }, { Status: "ok" }],
            "A connection that fails before it writes anything is passed over");
    }

    [Fact]
    public async Task AFailurePartwayThroughEndsTheAnswer()
    {
        var grok = 0;
        using var http = new HttpClient(new Stub((req, _) =>
        {
            if (req.RequestUri!.Host != "api.openai.com") grok++;
            return Ok(Events(new { type = "response.output_text.delta", delta = "hel" },
                new { type = "error", code = "server_error", message = "The server had an error." }));
        }));
        var pieces = new List<string>();
        var failed = await Assert.ThrowsAsync<UnavailableException>(async () =>
        {
            await foreach (var piece in new HerrickAI(new() { OpenAI = Api(), Grok = Api() }, http).StreamAsync("hi"))
                pieces.Add(piece);
        });
        Assert.True(pieces is ["hel"] && failed.Attempts is [{ Id: "openai-api", Status: "server_error", Skipped: false }] &&
            grok == 0, "Text already read can't be taken back, so no other connection takes over");
    }

    [Fact]
    public async Task ACliThatCantStreamGivesItsAnswerWhole()
    {
        var (pieces, result) = await ReadAsync(new HerrickAI(new() { Grok = Cli() }).StreamAsync("Say ok."));
        Assert.True(pieces is ["ok"] && result.Text == "ok" && result.Route.Id == "grok-cli",
            "A connection that can't stream gives its answer in one piece");
    }

    [Fact]
    public async Task ClaudeCodeStreamsItsAnswer()
    {
        var (pieces, result) = await ReadAsync(new HerrickAI(new() { Claude = Cli() }).StreamAsync("Say ok."));
        Assert.True(pieces is ["o", "k"] && result.Text == "ok" && result.Route.Id == "claude-cli" &&
            result.Usage?.OutputTokens == 5 && result.Limits?.Any(l => l.Name == "5-hour") == true,
            "Claude Code passes on its answer as it's written, and the result still has its usage and plan windows");
    }

    [Fact]
    public async Task AStreamIsTextAndIsReadOnce()
    {
        using var http = new HttpClient(new Stub((_, _) => Ok(Events(new { type = "response.output_text.delta", delta = "hello" },
            new { type = "response.completed", response = JsonNode.Parse(Good) }))));
        var ai = new HerrickAI(new() { OpenAI = Api() }, http);
        Assert.Throws<ArgumentException>(() => ai.StreamAsync(new Prompt("Describe it.") { Schema = """{"type":"object"}""" }));
        var answer = ai.StreamAsync("hi");
        Assert.Throws<InvalidOperationException>(() => answer.Result);
        await ReadAsync(answer);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ReadAsync(answer));
        Assert.True(answer.Result.Text == "hello", "A JSON answer can't stream, and an answer is read once");
    }

    // The Desktop's stream: the answer in chunks, then a last chunk with the connection and every attempt.
    static HttpResponseMessage DesktopEvents(params object[] chunks) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(chunks.Select(c => $"data: {JsonSerializer.Serialize(c, JsonSerializerOptions.Web)}\n\n"))
            + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
    };

    static object Piece(string content) => new { @object = "chat.completion.chunk", model = "herrick-ai",
        choices = new[] { new { index = 0, delta = new { content }, finish_reason = (string?)null } } };

    [Fact]
    public async Task TheDesktopStreamsTheAnswerAndThenItsAttempts()
    {
        JsonNode? sent = null;
        var attempt = new Attempt("r1", "claude-cli", "ok", Provider: "claude", Mode: "cli", Model: "claude-reported",
            Usage: new(10, 4));
        using var http = new HttpClient(new Stub((_, body) =>
        {
            sent = JsonNode.Parse(body);
            return DesktopEvents(Piece("hel"), Piece("lo"), new { @object = "chat.completion.chunk", model = "herrick-ai",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
                herrick = new { connection = "claude-cli", model = "claude-opus-5-5", attempts = new[] { attempt } } });
        }));
        var (pieces, result) = await ReadAsync(new HerrickDesktop("my-app", http: http).StreamAsync("Say hello."));
        Assert.True((bool?)sent!["stream"] == true && pieces is ["hel", "lo"] && result.Text == "hello" &&
            result.Route is { Id: "claude-cli", Model: "claude-opus-5-5" } && result.Model == "claude-reported" &&
            result.Usage is { TotalTokens: 14 }, "The Desktop's chunks arrive as text, and its last chunk becomes the result");

        using var broken = new HttpClient(new Stub((_, _) => DesktopEvents(Piece("hel"), new
        {
            error = new { message = "The answer stopped partway: claude-cli (timeout)", type = "failed" },
            herrick = new { attempts = new[] { new Attempt("r2", "claude-cli", "timeout", Provider: "claude", Mode: "cli") } }
        })));
        var failed = await Assert.ThrowsAsync<UnavailableException>(() =>
            ReadAsync(new HerrickDesktop("my-app", http: broken).StreamAsync("Say hello.")));
        Assert.True(failed.Attempts is [{ Status: "timeout" }], "An error chunk ends the answer with the attempts");
    }
}
