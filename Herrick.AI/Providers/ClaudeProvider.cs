using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCode.Cli;

namespace Herrick.AI.Providers;

internal sealed partial class ClaudeProvider(Route route) : Provider(route)
{
    public override async Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct)
    {
        return await api.PostAsync("https://api.anthropic.com/v1/messages", await BuildApiBodyAsync(api, ct), Parse, ct,
            ("x-api-key", api.Key), ("anthropic-version", "2023-06-01"));
    }

    internal override async Task<object> BuildApiBodyAsync(ApiCall api, CancellationToken ct)
    {
        var content = await api.PartsAsync(
            text => new { type = "text", text },
            image => new { type = "image", source = new { type = "base64", media_type = image.Mime, data = image.Data } }, ct);

        var body = new
        {
            model = Route.Model,
            messages = new[] { new { role = "user", content } },
            max_tokens = api.MaxOutputTokens,
            output_config = Effort == null && api.Schema == null ? null : new
            {
                effort = Effort,
                format = api.Schema is not { } schema ? null : new { type = "json_schema", schema }
            }
        };
        return body;
    }

    internal override Reply ParseApiReply(JsonNode doc) => Parse(doc);

    static Reply Parse(JsonNode doc)
    {
        var text = (string?)doc["stop_reason"] is "end_turn" or "stop_sequence" ? ApiCall.Text(doc["content"]) : "";
        var u = doc["usage"];
        var cached = (long?)u?["cache_read_input_tokens"];
        var input = (long?)u?["input_tokens"] + (cached ?? 0) + ((long?)u?["cache_creation_input_tokens"] ?? 0);
        return new(text, (string?)doc["model"], Usage: u == null ? null : new(input, (long?)u["output_tokens"], cached));
    }

    static Limit[]? Windows(ClaudeRateLimits? limits) => limits?.Windows.Select(w =>
        new Limit(w.Key + " percent", Math.Clamp((1.0 - (double)w.Value.Utilization) * 100, 0, 100)
            .ToString("0.##", CultureInfo.InvariantCulture), w.Value.ResetsAt?.ToString("O"))).ToArray();
    static DateTimeOffset? Reset(ClaudeRateLimits? limits, CliCall cli) => limits?.Windows.Values
        .Where(w => w.Utilization >= 1).Select(w => (DateTimeOffset?)(w.ResetsAt ?? cli.Later)).Max();

    public override async Task<Reply> QueryLocalAsync(CliCall cli, CancellationToken ct)
    {
        var request = cli.Request;
        string[] overrides = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
            "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"];
        if (overrides.Any(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
            throw new Miss("Claude auth override present");
        var options = new ClaudeOptions
        {
            Model = Route.Model, Effort = Effort == null ? (ClaudeEffort?)null : (ClaudeEffort)Effort,
            CliPath = Route.CliPath,
            Timeout = cli.Timeout
        };
        var client = new ClaudeClient(options);
        var parts = request.Parts.Select(p => p.ImagePath is null ? ClaudeContent.Text(p.Text!) : ClaudeContent.Image(p.ImagePath));
        try
        {
            ClaudeResult result = request.Schema == null ? await client.QueryAsync(parts, ct)
                : await client.QueryAsync<JsonElement>(parts, request.Schema, ct);
            var u = result.Usage;
            return new(result.Text, result.Model, Reset(result.RateLimits, cli),
                new(u.TotalInputTokens, u.OutputTokens, u.CacheReadInputTokens, (decimal)u.CostUsd),
                Windows(result.RateLimits));
        }
        catch (ClaudeException ex)
        {
            var reset = Reset(ex.RateLimits, cli);
            throw new Miss(reset == null ? "Claude CLI error" : "plan exhausted",
                reset ?? cli.Later, Windows(ex.RateLimits));
        }
    }
}
