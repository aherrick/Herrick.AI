using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>Google's Gemini API. Native batches send and return their requests inline.</summary>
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
        readonly StringBuilder text = new();
        JsonObject? last;

        public override void Read(JsonNode e, Call call)
        {
            if (e["error"] != null) throw new Miss((string?)e["error"]?["status"] ?? "stream error", call.Later);
            foreach (var part in e["candidates"]?[0]?["content"]?["parts"] as JsonArray ?? [])
                if (part?["thought"]?.GetValue<bool>() != true && (string?)part?["text"] is { } piece)
                {
                    text.Append(piece);
                    call.Write(piece);
                }
            last = e as JsonObject;
        }

        public override JsonNode? Whole
        {
            get
            {
                if (last?["candidates"]?[0] is JsonObject candidate)
                    candidate["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = text.ToString() }) };
                return last;
            }
        }
    }

    public override async Task<object> BodyAsync(Call call, CancellationToken ct)
    {
        var parts = await call.PartsAsync(
            text => new { text },
            image => new { inlineData = new { mimeType = image.Mime, data = image.Data } }, ct);
        return new
        {
            systemInstruction = call.Prompt.Instructions is { } text ? new { parts = new[] { new { text } } } : null,
            contents = new[] { new { role = "user", parts } },
            generationConfig = new
            {
                maxOutputTokens = call.MaxOutputTokens,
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

    public async Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests,
        CancellationToken ct)
    {
        var job = await call.PostAsync("models/" + Uri.EscapeDataString(Model) + ":batchGenerateContent", new
        {
            batch = new
            {
                display_name = "Herrick.AI",
                input_config = new { requests = new { requests = requests.Select(r =>
                    new { request = r.Body, metadata = new { key = r.Id } }) } }
            }
        }, ct);
        return call.SubmittedId(job, "name");
    }

    public Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct) =>
        call.GetAsync("batches/" + Uri.EscapeDataString(id["batches/".Length..]), ct);

    public BatchStatus BatchStatus(JsonNode job)
    {
        var state = job["metadata"]?["state"]?.ToString() ?? job["state"]?.ToString() ?? "unknown";
        return new(state, (bool?)job["done"] == true ||
            state is "JOB_STATE_SUCCEEDED" or "JOB_STATE_FAILED" or "JOB_STATE_CANCELLED" or "JOB_STATE_EXPIRED" or
                "BATCH_STATE_SUCCEEDED" or "BATCH_STATE_FAILED" or "BATCH_STATE_CANCELLED" or "BATCH_STATE_EXPIRED");
    }

    public Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var inline = job["response"]?["inlinedResponses"] ?? job["output"]?["inlinedResponses"] ??
            job["dest"]?["inlinedResponses"];
        var rows = inline as JsonArray ?? inline?["inlinedResponses"] as JsonArray;
        if (rows == null)
        {
            if (job["response"]?["responsesFile"] != null || job["dest"]?["fileName"] != null)
                throw new NotSupportedException("V1 Gemini batches support inline results only.");
            return Task.FromResult<IReadOnlyList<BatchReply>>([]);
        }
        if (rows.Count != handle.RequestIds.Count && rows.Any(row => row?["metadata"]?["key"] == null))
            throw new JsonException("Gemini returned an incomplete unkeyed result list.");
        IReadOnlyList<BatchReply> replies = rows.Select((row, index) =>
        {
            var id = row?["metadata"]?["key"]?.ToString() ?? handle.RequestIds[index];
            return row?["response"] != null ? new BatchReply(id, row["response"], null) :
                new BatchReply(id, null, row?["error"]?["status"]?.ToString() ??
                    row?["error"]?["code"]?.ToString() ?? "unknown error");
        }).ToArray();
        return Task.FromResult(replies);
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
        var u = reply?["usage"] as JsonObject;
        // The final event totals every step, thinking and cache hits included.
        return new((string?)reply?["response"] ?? "", Usage: u == null ? null : new(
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
