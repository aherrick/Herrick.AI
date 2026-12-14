using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed partial class GeminiProvider(Route route) : Provider(route)
{
    public override bool SupportsQuotaQuery => Route.Mode == "local";

    public override async Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(Route.Model)}:generateContent";
        return await api.PostAsync(url, await BuildApiBodyAsync(api, ct), Parse, ct, ("x-goog-api-key", api.Key));
    }

    internal override async Task<object> BuildApiBodyAsync(ApiCall api, CancellationToken ct)
    {
        var parts = await api.PartsAsync(
            text => new { text },
            image => new { inlineData = new { mimeType = image.Mime, data = image.Data } }, ct);

        var body = new
        {
            contents = new[] { new { role = "user", parts } },
            generationConfig = new
            {
                maxOutputTokens = api.MaxOutputTokens,
                responseJsonSchema = api.Schema,
                responseMimeType = api.Request.Schema == null ? null : "application/json",
                thinkingConfig = Effort == null ? null : new { thinkingLevel = Effort.ToUpperInvariant() }
            }
        };
        return body;
    }

    internal override Reply ParseApiReply(JsonNode doc) => Parse(doc);

    static Reply Parse(JsonNode doc)
    {
        var candidate = doc["candidates"]?[0];
        var text = (string?)candidate?["finishReason"] == "STOP" ? ApiCall.Text(candidate["content"]?["parts"]) : "";
        var u = doc["usageMetadata"];
        var output = (long?)u?["candidatesTokenCount"];
        if ((long?)u?["thoughtsTokenCount"] is { } thoughts) output = (output ?? 0) + thoughts;
        return new(text, (string?)doc["modelVersion"], Usage: u == null ? null : new(
            (long?)u["promptTokenCount"], output, (long?)u["cachedContentTokenCount"]));
    }

    public override async Task<Reply> QueryLocalAsync(CliCall cli, CancellationToken ct)
    {
        if (cli.Request.Parts.Any(p => p.ImagePath != null)) return await AcpCall.QueryAsync(cli, Route, ct);
        List<string> args = ["--model", Route.Model];
        if (Effort != null) args.AddRange(["--effort", Effort]);
        if (cli.Request.Schema != null) args.AddRange(["--json-schema", cli.Request.Schema]);
        // Plan mode asks for approval. Request a direct answer and restrict tools for this invocation.
        const string settings = """
            {"permissions":{"deny":["command(*)","read_file(*)","write_file(*)","read_url(*)","execute_url(*)","mcp(*)"]}}
            """;
        args.AddRange(["--input-format", "stream-json", "--output-format", "stream-json",
            "--disable-slash-commands", "--settings", settings]);
        var input = JsonSerializer.Serialize(new { @event = "user", message = new { content = cli.TextPrompt() } });
        var run = await cli.RunAsync(Route.CliPath ?? "agy", args, input + "\n", ct);
        var result = CliCall.Events(run.Out).LastOrDefault(e => (string?)e["event"] == "result");
        var reply = result?["result"];
        var usage = reply?["usage"] as JsonObject;
        long? Tokens(string name) => usage?[name] is JsonValue value && value.TryGetValue<long>(out var count)
            ? count : null;
        // The final event includes every step. Thinking and cache hits are already counted.
        return new((string?)reply?["response"] ?? "", Usage: usage == null ? null : new(
            Tokens("input_tokens"), Tokens("output_tokens"), Tokens("cache_read_tokens"),
            ThinkingTokens: Tokens("thinking_tokens")));
    }

    public override async Task<Limit[]?> ReadQuotaAsync(CliCall cli, CancellationToken ct)
    {
        var run = await cli.RunAsync(Route.CliPath ?? "agy", ["usage", "--json"], "", ct);
        var groups = JsonNode.Parse(run.Out)?["command"]?["data"]?["groups"] as JsonArray;
        if (groups == null) return null;

        var limits = new List<Limit>();
        foreach (var group in groups)
        {
            // Other model families have separate allowances.
            if (Route.Model.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) &&
                group?["name"]?.ToString().StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) != true)
                continue;
            if (group?["buckets"] is not JsonArray buckets) continue;
            foreach (var bucket in buckets)
            {
                if (bucket?["remaining_fraction"] is not JsonValue value ||
                    !value.TryGetValue<double>(out var fraction) || fraction is < 0 or > 1) continue;
                var name = (string?)bucket["name"] ?? "quota";
                var label = $"{group["name"]} {name.Replace(" Remaining", "")}".Trim();
                limits.Add(new(label + " percent", (fraction * 100).ToString("0.################", CultureInfo.InvariantCulture),
                    (string?)bucket["reset_time"]));
            }
        }
        return limits.Count == 0 ? null : limits.ToArray();
    }
}
