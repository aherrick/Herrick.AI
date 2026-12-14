using System.Globalization;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed class GrokProvider(Route route) : ResponsesProvider(route, "https://api.x.ai/v1/responses")
{
    bool overageDisabled;
    public override bool SupportsQuotaQuery => Route.Mode == "local";

    protected override ProviderQuota QuotaFrom(Limit[]? limits, DateTimeOffset now, DateTimeOffset fallback)
    {
        var quota = base.QuotaFrom(limits, now, fallback);
        return Route.Mode == "local" && !overageDisabled ? quota with { RetryAt = null } : quota;
    }

    public override async Task<Reply> QueryLocalAsync(CliCall cli, CancellationToken ct)
    {
        if (cli.Request.Parts.Any(p => p.ImagePath != null)) return await AcpCall.QueryAsync(cli, Route, ct);
        var file = Path.Combine(cli.DirectoryPath, "input.txt");
        await File.WriteAllTextAsync(file, cli.TextPrompt(), ct);
        List<string> args = ["--no-memory", "--model", Route.Model];
        if (Effort != null) args.AddRange(["--effort", Effort]);
        if (cli.Request.Schema != null) args.AddRange(["--json-schema", cli.Request.Schema]);
        args.AddRange(["--prompt-file", file, "--output-format", "json", "--max-turns", "1", "--tools", "read_file", "--deny", "Read(*)"]);
        var run = await cli.RunAsync(Route.CliPath ?? "grok", args, "", ct);
        var doc = JsonNode.Parse(run.Out) as JsonObject ?? throw new Miss("unexpected Grok response");
        if (doc["is_error"]?.ToString() == "true") throw new Miss("Grok CLI error", cli.Later);
        var u = doc["usage"] as JsonObject;
        long? Count(string key) => u?[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
        var output = Count("output_tokens");
        var input = Count("total_tokens") - output ?? Count("input_tokens");
        return new((string?)doc["result"] ?? (string?)doc["text"] ?? "",
            Usage: u == null ? null : new(input, output, Count("cache_read_input_tokens"),
                ThinkingTokens: Count("reasoning_tokens")));
    }

    public override async Task<Limit[]?> ReadQuotaAsync(CliCall cli, CancellationToken ct)
    {
        var run = await cli.RunAsync(Route.CliPath ?? "grok", ["usage", "--json"], "", ct);
        var doc = JsonNode.Parse(run.Out);
        overageDisabled = doc?["payAsYouGo"]?["mode"]?.ToString() == "disabled";
        if (doc?["usedPercent"] is not JsonValue p || !p.TryGetValue<double>(out var used) || used is < 0 or > 100)
            return null;
        return [new Limit("Grok plan percent", (100 - used).ToString("0.################", CultureInfo.InvariantCulture),
            (string?)doc["resetsAt"])];
    }
}
