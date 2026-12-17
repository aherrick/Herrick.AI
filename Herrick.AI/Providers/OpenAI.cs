using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>The Responses protocol, which OpenAI and xAI share.</summary>
internal abstract class ResponsesApi(Route route, string url) : ApiProvider(route)
{
    protected override string Url(Call call) => url;
    public override (string Name, string Value)[] Headers(string key) => [("Authorization", "Bearer " + key)];

    public override async Task<object> BodyAsync(Call call, CancellationToken ct)
    {
        var content = await call.PartsAsync(
            text => new { type = "input_text", text },
            image => new { type = "input_image", image_url = image.Url }, ct);
        return new
        {
            model = Model,
            instructions = call.Prompt.Instructions,
            store = false,
            input = new[] { new { role = "user", content } },
            reasoning = Effort == null ? null : new { effort = Effort },
            text = call.Schema is not { } schema ? null : new
            {
                format = new { type = "json_schema", name = "answer", strict = true, schema }
            },
            stream = call.Streams ? true : (bool?)null
        };
    }

    protected override Streamed NewStream() => new ResponseStream();

    /// <summary>A streamed response: its text arrives in deltas, and the whole response comes at the end.</summary>
    sealed class ResponseStream : Streamed
    {
        JsonNode? whole;

        public override void Read(JsonNode e, Call call)
        {
            switch ((string?)e["type"])
            {
                case "response.output_text.delta":
                    call.Write(e["delta"]?.ToString() ?? "");
                    break;
                case "response.completed" or "response.incomplete" or "response.failed":
                    whole = e["response"];
                    break;
                case "error":
                    throw new Miss(e["code"]?.ToString() ?? "stream error", call.Later);
            }
        }

        public override JsonNode? Whole => whole;
    }

    public override Reply Parse(JsonNode doc)
    {
        var text = (string?)doc["status"] == "completed"
            ? string.Concat(doc["output"]?.AsArray()
                .Where(n => (string?)n?["type"] == "message")
                .Select(n => TextOf(n?["content"])) ?? [])
            : "";
        var u = doc["usage"];
        return new(text, (string?)doc["model"], u == null ? null : new(
            u["input_tokens"].Long(), u["output_tokens"].Long(), u["input_tokens_details"]?["cached_tokens"].Long(),
            // xAI reports cost in ten-billionths of a dollar.
            CostUsd: u["cost_in_usd_ticks"] is JsonValue cost && cost.TryGetValue<decimal>(out var ticks)
                ? ticks / 10_000_000_000m : null));
    }
}

/// <summary>OpenAI's API. Native batches upload a JSONL file and finish within 24 hours.</summary>
internal sealed class OpenAIApi(Route route) : ResponsesApi(route, "https://api.openai.com/v1/responses"), IBatchApi
{
    public string BatchRoot => "https://api.openai.com/v1/";

    public async Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests,
        CancellationToken ct)
    {
        var jsonl = string.Join("\n", requests.Select(r => JsonSerializer.Serialize(new
            { custom_id = r.Id, method = "POST", url = "/v1/responses", body = r.Body }, BatchCall.Json))) + "\n";
        var bytes = Encoding.UTF8.GetBytes(jsonl);
        if (bytes.Length > BatchCall.MaxBytes) throw new ArgumentException("V1 batch input exceeds 16 MiB.");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("batch"), "purpose");
        form.Add(new ByteArrayContent(bytes), "file", "requests.jsonl");
        var upload = await call.JsonAsync(HttpMethod.Post, "files", form, false, ct);
        call.InputFileId = upload["id"]?.ToString() ?? throw new JsonException("Missing batch input file ID.");
        var job = await call.PostAsync("batches", new
            { input_file_id = call.InputFileId, endpoint = "/v1/responses", completion_window = "24h" }, ct);
        return call.SubmittedId(job, "id");
    }

    public Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct) =>
        call.GetAsync("batches/" + Uri.EscapeDataString(id), ct);

    public BatchStatus BatchStatus(JsonNode job)
    {
        var state = job["status"]?.ToString() ?? "unknown";
        return new(state, state is "completed" or "failed" or "expired" or "cancelled");
    }

    public async Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job,
        CancellationToken ct)
    {
        var replies = new List<BatchReply>();
        foreach (var field in new[] { "output_file_id", "error_file_id" })
        {
            if (job[field]?.ToString() is not { Length: > 0 } file) continue;
            foreach (var row in await call.LinesAsync("files/" + Uri.EscapeDataString(file) + "/content", ct))
            {
                var id = row["custom_id"]?.ToString() ?? throw new JsonException("Missing batch result ID.");
                var response = row["response"];
                var code = (int?)response?["status_code"];
                replies.Add(code is >= 200 and < 300 && response?["body"] != null
                    ? new(id, response["body"], null)
                    : new(id, null, row["error"]?["code"]?.ToString() ?? $"HTTP {code?.ToString() ?? "unknown"}"));
            }
        }
        return replies;
    }
}

/// <summary>
/// Codex CLI signed in with ChatGPT. Each prompt runs a fresh, ephemeral exec. The app server reports the plan's
/// windows and credits without inference, so that check is free. A home is Codex's own folder, CODEX_HOME, which holds
/// another account's sign-in.
/// </summary>
internal sealed class CodexCli(Route route) : Provider(route), IQuotaCheck
{
    // Codex on the PATH, or else the copy in OpenAI's VS Code extension, which shares its sign-in.
    string Exe => CliPath ?? (Call.OnPath("codex") == null ? InVsCode() : null) ?? "codex";

    /// <summary>The newest codex in OpenAI's extension for VS Code or VS Code Insiders, or null.</summary>
    static string? InVsCode()
    {
        var file = OperatingSystem.IsWindows() ? "codex.exe" : "codex";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            return new[] { ".vscode", ".vscode-insiders" }
                .Select(folder => Path.Combine(home, folder, "extensions"))
                .Where(Directory.Exists)
                .SelectMany(extensions => Directory.EnumerateDirectories(extensions, "openai.chatgpt-*"))
                .Select(extension => Path.Combine(extension, "bin"))
                .Where(Directory.Exists)
                .SelectMany(bin => Directory.EnumerateFiles(bin, file, SearchOption.AllDirectories))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        // An API-key login would bill the API instead of the ChatGPT plan.
        var home = HomeIn("CODEX_HOME");
        var (loginOut, loginErr) = await call.RunAsync(Exe, ["login", "status"], "", ct, home);
        var login = loginOut + loginErr;
        if (!login.Contains("Logged in using ChatGPT", StringComparison.OrdinalIgnoreCase) &&
            !login.Contains("Logged in with ChatGPT", StringComparison.OrdinalIgnoreCase))
            throw new Miss("ChatGPT login required", call.Later);

        var answer = Path.Combine(call.Folder, "answer.txt");
        List<string> args = ["exec", "--ephemeral", "-c", "features.memories=false", "--skip-git-repo-check",
            "--sandbox", "read-only", "--json", "--model", Model, "--output-last-message", answer];
        if (Effort != null) args.AddRange(["-c", $"model_reasoning_effort=\"{Effort}\""]);
        if (call.Prompt.Schema is { } schema)
        {
            var path = Path.Combine(call.Folder, "schema.json");
            await File.WriteAllTextAsync(path, schema, ct);
            args.AddRange(["--output-schema", path]);
        }
        // codex exec has no system prompt, so instructions come first.
        var prompt = new StringBuilder();
        if (call.Prompt.Instructions is { } instructions) prompt.AppendLine(instructions).AppendLine();
        var images = 0;
        foreach (var part in call.Prompt.Parts)
        {
            if (part.ImagePath is not { } file)
            {
                prompt.AppendLine(part.Value);
                continue;
            }
            prompt.AppendLine($"[Attached image {++images}]");
            args.AddRange(["--image", Path.GetFullPath(file)]);
        }
        args.Add("-");
        var (output, _) = await call.RunAsync(Exe, args, prompt.ToString(), ct, home);
        var u = Call.JsonLines(output).LastOrDefault(e => (string?)e["type"] == "turn.completed")?["usage"];
        var text = File.Exists(answer) ? await File.ReadAllTextAsync(answer, ct) : "";
        return new(text, Usage: u == null ? null : new(
            u["input_tokens"].Long(), u["output_tokens"].Long(), u["cached_input_tokens"].Long()));
    }

    public async Task<Quota?> ReadQuotaAsync(Call call, CancellationToken ct)
    {
        await using var server = new StdioSession(call.Start(Exe, ["app-server", "--listen", "stdio://"],
            HomeIn("CODEX_HOME")), "Codex app server", call.Later);
        await server.SendAsync(new { id = 1, method = "initialize", @params = new
            { clientInfo = new { name = "herrick-ai", title = "Herrick.AI", version = "1.0.0" } } }, ct);
        await server.ReceiveAsync(1, ct);
        await server.SendAsync(new { method = "initialized" }, ct);
        await server.SendAsync(new { id = 2, method = "account/rateLimits/read" }, ct);
        var result = await server.ReceiveAsync(2, ct);

        var bucket = result["rateLimitsByLimitId"]?["codex"] ?? result["rateLimits"];
        if (bucket == null || bucket["limitId"]?.ToString() is { } id && id != "codex") return null;
        var limits = new List<Limit>();
        foreach (var name in new[] { "primary", "secondary" })
            if (bucket[name] is { } window && window["usedPercent"].Double() is { } used)
                limits.Add(new(WindowName(window["windowDurationMins"].Long()) ?? name,
                    Math.Clamp(100 - used, 0, 100), LimitUnit.Percent,
                    window["resetsAt"].Long() is { } reset ? DateTimeOffset.FromUnixTimeSeconds(reset) : null));
        var credits = bucket["credits"];
        if (double.TryParse(credits?["balance"]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var balance))
            limits.Add(new("credits", balance, LimitUnit.Credits));
        // Purchased credits keep Codex answering after a window runs out.
        return new(limits, Overage: (bool?)credits?["hasCredits"] == true || (bool?)credits?["unlimited"] == true);
    }

    static string? WindowName(long? minutes) => minutes > 0 ? Limit.Window(TimeSpan.FromMinutes(minutes.Value)) : null;
}
