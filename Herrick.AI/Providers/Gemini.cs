using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>Google's Gemini API. With batch on, each request goes to its Batch API.</summary>
internal sealed class GeminiApi(Route route) : ApiProvider(route), IBatchApi
{
    public string BatchRoot => "https://generativelanguage.googleapis.com/v1beta/";
    protected override string Url(Call call) => $"{BatchRoot}models/{Uri.EscapeDataString(Model)}:" +
        (call.Streams ? "streamGenerateContent?alt=sse" : "generateContent");
    public override (string Name, string Value)[] Headers(string key) => [("x-goog-api-key", key)];

    protected override Streamed NewStream() => new ContentStream();

    /// <summary>A streamed answer: each event is a piece of the response, and the last has its finish and counts.</summary>
    sealed class ContentStream : Streamed
    {
        JsonObject? last;

        public override void Read(JsonNode e, Call call)
        {
            if (e["error"] != null) throw new Miss((string?)e["error"]?["status"] ?? "stream error", call.Later);
            foreach (var part in e["candidates"]?[0]?["content"]?["parts"] as JsonArray ?? [])
                if (part?["thought"]?.GetValue<bool>() != true && (string?)part?["text"] is { } piece) Add(piece, call);
            last = e as JsonObject;
        }

        public override JsonNode? Whole
        {
            get
            {
                if (last?["candidates"]?[0] is JsonObject candidate)
                    candidate["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = Text.ToString() }) };
                return last;
            }
        }
    }

    public override async Task<object> BodyAsync(Call call, CancellationToken ct)
    {
        var parts = await call.Prompt.PartsAsync(
            text => new { text },
            image => new { inlineData = new { mimeType = image.Mime, data = image.Data } }, ct);
        return new
        {
            systemInstruction = call.Prompt.Instructions is { } text ? new { parts = new[] { new { text } } } : null,
            contents = new[] { new { role = "user", parts } },
            generationConfig = new
            {
                responseJsonSchema = call.Schema,
                responseMimeType = call.Prompt.Schema == null ? null : "application/json",
                thinkingConfig = Effort == null ? null : new { thinkingLevel = Effort.ToUpperInvariant() }
            }
        };
    }

    public override Reply Parse(JsonNode doc)
    {
        var candidate = doc["candidates"]?[0];
        var text = (string?)candidate?["finishReason"] == "STOP" ? TextOf(candidate["content"]?["parts"]) : "";
        var u = doc["usageMetadata"];
        // Thinking is billed as output.
        var output = u?["candidatesTokenCount"].Long();
        if (u?["thoughtsTokenCount"].Long() is { } thoughts) output = (output ?? 0) + thoughts;
        return new(text, (string?)doc["modelVersion"], u == null ? null : new(
            u["promptTokenCount"].Long(), output, u["cachedContentTokenCount"].Long()));
    }

    public async Task<string> SubmitAsync(BatchCall batch, object request, CancellationToken ct) => BatchCall.Id(
        await batch.PostAsync("models/" + Uri.EscapeDataString(Model) + ":batchGenerateContent", new
        {
            batch = new
            {
                display_name = "Herrick.AI",
                input_config = new
                {
                    requests = new { requests = new[] { new { request, metadata = new { key = "prompt" } } } }
                }
            }
        }, ct), "name");

    // A batch's name is batches/ and its ID.
    public async Task<JsonNode?> EndedAsync(BatchCall batch, string id, CancellationToken ct)
    {
        var job = await batch.GetAsync("batches/" + Uri.EscapeDataString(id["batches/".Length..]), ct);
        return (bool?)job["done"] == true || State(job) is "JOB_STATE_SUCCEEDED" or "JOB_STATE_FAILED" or
            "JOB_STATE_CANCELLED" or "JOB_STATE_EXPIRED" or "BATCH_STATE_SUCCEEDED" or "BATCH_STATE_FAILED" or
            "BATCH_STATE_CANCELLED" or "BATCH_STATE_EXPIRED" ? job : null;
    }

    static string State(JsonNode job) => (string?)job["metadata"]?["state"] ?? (string?)job["state"] ?? "unknown";

    // The answer, or why there is none, is inside the batch. A batch that failed as a whole has neither, and says why
    // itself.
    public Task<JsonNode> AnswerAsync(BatchCall batch, string id, JsonNode ended, CancellationToken ct)
    {
        var inline = ended["response"]?["inlinedResponses"] ?? ended["output"]?["inlinedResponses"] ??
            ended["dest"]?["inlinedResponses"];
        var row = (inline as JsonArray ?? inline?["inlinedResponses"] as JsonArray)?.FirstOrDefault();
        if (row?["response"] is { } response) return Task.FromResult(response);
        throw row?["error"] is JsonObject error
            ? BatchCall.Failed((string?)error["status"] ?? "error", (string?)error["message"])
            : BatchCall.Failed(State(ended), (string?)ended["error"]?["message"]);
    }
}

/// <summary>
/// The Antigravity CLI (agy) signed in with Google. Text prompts stream through its headless mode with every tool
/// denied; prompts with images go over ACP. Its usage command reads the allowance for free.
/// </summary>
internal sealed class GeminiCli(Route route) : Provider(route), IQuotaCheck
{
    // Plan mode would ask for approval, so deny every tool and ask for a direct answer.
    const string NoTools = """
        {"permissions":{"deny":["command(*)","read_file(*)","write_file(*)","read_url(*)","execute_url(*)","mcp(*)"]}}
        """;

    string Exe => CliPath ?? "agy";

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        if (call.Prompt.HasImages)
            return await Acp.QueryAsync(call, new(Exe, ["acp"], Model, ThoughtLevel: Effort), ct);
        List<string> args = ["--model", Model];
        if (Effort != null) args.AddRange(["--effort", Effort]);
        if (call.Prompt.Schema != null) args.AddRange(["--json-schema", call.Prompt.Schema]);
        args.AddRange(["--input-format", "stream-json", "--output-format", "stream-json",
            "--disable-slash-commands", "--settings", NoTools]);
        var input = JsonSerializer.Serialize(new { @event = "user", message = new { content = call.TextPrompt() } });
        var (output, _) = await call.RunAsync(Exe, args, input + "\n", ct);
        var reply = Call.JsonLines(output).LastOrDefault(e => (string?)e["event"] == "result")?["result"];
        // The final event totals every step, thinking and cache hits included.
        return new((string?)reply?["response"] ?? "", Usage: reply?["usage"] is not JsonObject u ? null : new(
            u["input_tokens"].Long(), u["output_tokens"].Long(), u["cache_read_tokens"].Long(),
            ThinkingTokens: u["thinking_tokens"].Long()));
    }

    public async Task<Quota?> ReadQuotaAsync(Call call, CancellationToken ct)
    {
        var (output, _) = await call.RunAsync(Exe, ["usage", "--json"], "", ct);
        if (JsonNode.Parse(output)?["command"]?["data"]?["groups"] is not JsonArray groups) return null;
        var limits = new List<Limit>();
        foreach (var group in groups)
        {
            var name = group?["name"]?.ToString() ?? "";
            // Other model families have their own allowances.
            if (Model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase)) continue;
            if (group?["buckets"] is not JsonArray buckets) continue;
            foreach (var bucket in buckets)
            {
                if (bucket?["remaining_fraction"].Double() is not { } fraction || fraction is < 0 or > 1) continue;
                // A weekly bucket is named as every provider's week is, 7-day.
                var label = bucket["window"]?.ToString() == "weekly" ? Limit.Window(TimeSpan.FromDays(7))
                    : $"{name} {(bucket["name"]?.ToString() ?? "quota").Replace(" Remaining", "")}".Trim();
                limits.Add(new(label, Math.Round(fraction * 100, 2), LimitUnit.Percent,
                    Limit.ParseReset(bucket["reset_time"]?.ToString(), call.Now)));
            }
        }
        return limits.Count == 0 ? null : new(limits);
    }
}
