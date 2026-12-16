using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCode.Cli;

namespace Herrick.AI.Providers;

/// <summary>Anthropic's Messages API. Native batches use Message Batches.</summary>
internal sealed class ClaudeApi(Route route) : ApiProvider(route), IBatchApi
{
    // How much the model can write, which never changes, read from the Models API the first time a prompt needs it.
    int maxTokens;

    public string BatchRoot => "https://api.anthropic.com/v1/";
    protected override string Url(Call call) => BatchRoot + "messages";

    // A key that isn't scoped to a workspace names one with every request.
    public override (string Name, string Value)[] Headers(string key) =>
        Variables.Expand(Route.Workspace) is { Length: > 0 } workspace
            ? [("x-api-key", key), ("anthropic-version", "2023-06-01"), ("anthropic-workspace-id", workspace)]
            : [("x-api-key", key), ("anthropic-version", "2023-06-01")];

    // A schema is given as a tool that Claude is asked to call, and what it passes the tool is the answer. Claude's
    // strict JSON output, which would force the answer to match, refuses number ranges and big schemas, and Opus can't
    // be made to call a tool. Either way, the answer is checked against the whole schema. A tool's input must be an
    // object, so a schema of anything else still goes to the strict output.
    const string AnswerTool = "answer";

    public override async Task<object> BodyAsync(Call call, CancellationToken ct)
    {
        var content = await call.PartsAsync(
            text => new { type = "text", text },
            image => new { type = "image", source = new { type = "base64", media_type = image.Mime, data = image.Data } }, ct);
        var limit = await MaxTokensAsync(call, ct);
        var tool = call.Schema is JsonObject schema && schema["type"] is JsonValue type &&
            type.TryGetValue(out string? kind) && kind == "object" ? schema : null;
        var format = call.Schema is { } strict && tool == null ? new { type = "json_schema", schema = strict } : null;
        var instructions = tool == null ? call.Prompt.Instructions : string.Join("\n\n",
            new[] { call.Prompt.Instructions, $"Answer only by calling the {AnswerTool} tool." }.OfType<string>());
        return new
        {
            model = Model,
            // The tool and the instructions, which an app repeats in every prompt, are cached for 5 minutes from each
            // use. They cost a quarter more the first time and a tenth or less after. Too short to cache, they aren't.
            system = instructions == null ? null
                : new[] { new { type = "text", text = instructions, cache_control = new { type = "ephemeral" } } },
            messages = new[] { new { role = "user", content } },
            max_tokens = limit,
            tools = tool == null ? null : new[] { new { name = AnswerTool, description = "Your answer.", input_schema = tool } },
            output_config = Effort == null && format == null ? null : new { effort = Effort, format },
            stream = call.Streams ? true : (bool?)null
        };
    }

    // Claude's API takes no prompt without max_tokens, so each asks for as much as the model can write, and the
    // model answers at its own length.
    async Task<int> MaxTokensAsync(Call call, CancellationToken ct)
    {
        if (maxTokens == 0)
            maxTokens = (int?)(await call.GetAsync(BatchRoot + "models/" + Uri.EscapeDataString(Model), ct,
                Headers(call.Key)))["max_tokens"] ?? throw new Miss($"Claude didn't say how much {Model} can write");
        return maxTokens;
    }

    protected override Streamed NewStream() => new MessageStream();

    /// <summary>
    /// A streamed message: it starts with the message and its first counts, its text arrives in deltas, and its
    /// stop reason and final counts come at the end.
    /// </summary>
    sealed class MessageStream : Streamed
    {
        readonly StringBuilder text = new();
        JsonObject? message;

        public override void Read(JsonNode e, Call call)
        {
            var type = (string?)e["type"];
            var delta = e["delta"];
            if (type == "message_start") message = e["message"]?.DeepClone() as JsonObject;
            // Thinking arrives in deltas of its own, which are left out.
            else if (type == "content_block_delta" && (string?)delta?["type"] == "text_delta")
            {
                var piece = (string?)delta["text"] ?? "";
                text.Append(piece);
                call.Write(piece);
            }
            else if (type == "message_delta" && message != null)
            {
                message["stop_reason"] = delta?["stop_reason"]?.DeepClone();
                if (e["usage"] is JsonObject final && message["usage"] is JsonObject counts)
                    foreach (var (name, value) in final)
                        if (value != null) counts[name] = value.DeepClone();
            }
            else if (type == "error") throw new Miss((string?)e["error"]?["type"] ?? "stream error", call.Later);
        }

        public override JsonNode? Whole
        {
            get
            {
                if (message != null)
                    message["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.ToString() });
                return message;
            }
        }
    }

    public override Reply Parse(JsonNode doc)
    {
        // An answer given to the tool is what Claude passed it. Otherwise it's the text of a reply that finished.
        var text = (string?)doc["stop_reason"] switch
        {
            "tool_use" => (doc["content"] as JsonArray)?.FirstOrDefault(block =>
                (string?)block?["type"] == "tool_use" && (string?)block?["name"] == AnswerTool)?["input"]?.ToJsonString() ?? "",
            "end_turn" or "stop_sequence" => TextOf(doc["content"]),
            _ => ""
        };
        var u = doc["usage"];
        var cached = u?["cache_read_input_tokens"].Long();
        // input_tokens leaves out cache reads and writes; add them for the whole prompt.
        var input = u?["input_tokens"].Long() + (cached ?? 0) + (u?["cache_creation_input_tokens"].Long() ?? 0);
        return new(text, (string?)doc["model"], u == null ? null : new(input, u["output_tokens"].Long(), cached));
    }

    public async Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests,
        CancellationToken ct)
    {
        var job = await call.PostAsync("messages/batches", new
            { requests = requests.Select(r => new { custom_id = r.Id, @params = r.Body }) }, ct);
        return call.SubmittedId(job, "id");
    }

    public Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct) =>
        call.GetAsync("messages/batches/" + Uri.EscapeDataString(id), ct);

    public BatchStatus BatchStatus(JsonNode job)
    {
        var state = job["processing_status"]?.ToString() ?? "unknown";
        return new(state, state == "ended");
    }

    public async Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job,
        CancellationToken ct)
    {
        var id = job["id"]?.ToString() ?? throw new JsonException("Missing batch ID.");
        var rows = await call.LinesAsync("messages/batches/" + Uri.EscapeDataString(id) + "/results", ct);
        return rows.Select(row =>
        {
            var key = row["custom_id"]?.ToString() ?? throw new JsonException("Missing result ID.");
            var result = row["result"];
            return result?["type"]?.ToString() == "succeeded" && result["message"] != null
                ? new BatchReply(key, result["message"], null)
                : new BatchReply(key, null, result?["error"]?["error"]?["type"]?.ToString() ??
                    result?["type"]?.ToString() ?? "unknown error");
        }).ToArray();
    }
}

/// <summary>
/// Claude Code signed in to a Claude plan, through ClaudeCode.Cli. Each answer and each failure reports the plan's
/// windows, so they need no separate check.
/// </summary>
internal sealed class ClaudeCli(Route route) : Provider(route)
{
    // Any of these would make Claude Code bill an API account instead of the signed-in plan.
    static readonly string[] Overrides = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
        "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"];

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        if (Overrides.Any(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
            throw new Miss("Claude auth override present");
        // Instructions replace Claude Code's own system prompt, which is written for coding.
        var client = new ClaudeClient(new ClaudeOptions
        {
            Model = Model, Effort = Effort is { } effort ? (ClaudeEffort?)effort : null,
            CliPath = CliPath, Timeout = call.Timeout, SystemPrompt = call.Prompt.Instructions
        });
        var parts = call.Prompt.Parts.Select(p =>
            p.ImagePath is { } path ? ClaudeContent.Image(path) : ClaudeContent.Text(p.Value!));
        try
        {
            ClaudeResult result = call.Prompt.Schema is { } schema
                ? await client.QueryAsync<JsonElement>(parts, schema, ct)
                : call.Streams
                    ? await client.QueryAsync(parts, call.Write, ct)
                    : await client.QueryAsync(parts, ct);
            var u = result.Usage;
            // CostUsd is the API price of the query. A plan does not charge it.
            return new(result.Text, result.Model, new(u.TotalInputTokens, u.OutputTokens, u.CacheReadInputTokens,
                ApiEquivalentUsd: u.CostUsd), Windows(result.RateLimits));
        }
        catch (ClaudeException e)
        {
            var windows = Windows(e.RateLimits);
            throw new Miss(windows?.Any(w => w.Exhausted) == true ? "plan exhausted" : "Claude CLI error",
                call.Later, windows);
        }
    }

    // Rounded as Gemini's are, so 0.57 used reads 43% left and not 43.00000000000001.
    static Limit[]? Windows(ClaudeRateLimits? limits) => limits?.Windows.Select(w => new Limit(WindowName(w.Key),
        Math.Round(Math.Clamp((1 - w.Value.Utilization) * 100, 0, 100), 2), LimitUnit.Percent,
        w.Value.ResetsAt)).ToArray();

    // Claude Code names a window's length in words, as in five_hour, seven_day and seven_day_opus, a week of one model.
    static readonly (string Words, TimeSpan Length)[] Lengths =
        [("five_hour", TimeSpan.FromHours(5)), ("seven_day", TimeSpan.FromDays(7))];

    // As every provider's windows are named: 5-hour, 7-day, 7-day opus.
    static string WindowName(string key)
    {
        foreach (var (words, length) in Lengths)
            if (key.StartsWith(words, StringComparison.Ordinal))
                return Limit.Window(length) + key[words.Length..].Replace('_', ' ');
        return key.Replace('_', ' ');
    }
}
