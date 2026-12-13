using System.Text;

namespace Herrick.AI.Providers;

internal sealed class OpenAIProvider(Route route) : ResponsesProvider(route, "https://api.openai.com/v1/responses")
{
    readonly SemaphoreSlim codexQuotaGate = new(1, 1);
    CodexUsage? quota;

    internal async Task<CodexUsage> GetUsageAsync(CliCall cli, DateTimeOffset now, bool refresh, CancellationToken ct)
    {
        await codexQuotaGate.WaitAsync(ct);
        try
        {
            if (!refresh && quota != null && now - quota.CheckedAt < TimeSpan.FromSeconds(60) &&
                !new[] { quota.Primary, quota.Secondary }.Any(w => w?.ResetsAt <= now && w.ResetsAt > quota.CheckedAt))
                return quota;
            var result = await cli.ReadCodexQuotaAsync(Route.CliPath ?? "codex", ct);
            return quota = CodexUsage.Parse(result, now);
        }
        finally { codexQuotaGate.Release(); }
    }

    public override bool SupportsQuotaQuery => Route.Mode == "local";

    public override async Task<ProviderQuota?> CheckQuotaAsync(CliCall cli, CancellationToken ct)
    {
        if (Route.Mode != "local") return await base.CheckQuotaAsync(cli, ct);
        var usage = await GetUsageAsync(cli, cli.Now, false, ct);
        var limits = usage.Limits();
        var reset = new[] { usage.Primary, usage.Secondary }.Any(w => w?.UsedPercent >= 100)
            ? usage.ExhaustedUntil(cli.Now) ?? cli.Later : (DateTimeOffset?)null;
        return new(limits, usage.CheckedAt,
            usage.Credits is { HasCredits: false, Unlimited: false } ? reset : null);
    }

    public override async Task<Limit[]?> ReadQuotaAsync(CliCall cli, CancellationToken ct) =>
        (await GetUsageAsync(cli, cli.Now, true, ct)).Limits();

    public override async Task<Reply> QueryLocalAsync(CliCall cli, CancellationToken ct)
    {
        var exe = Route.CliPath ?? "codex";
        var login = await cli.RunAsync(exe, ["login", "status"], "", ct);
        var status = login.Out + login.Err;
        if (!status.Contains("Logged in using ChatGPT", StringComparison.OrdinalIgnoreCase)
            && !status.Contains("Logged in with ChatGPT", StringComparison.OrdinalIgnoreCase))
            throw new Miss("ChatGPT login required", cli.Later);

        var output = Path.Combine(cli.DirectoryPath, "answer.txt");
        List<string> args = ["exec", "--ephemeral", "-c", "features.memories=false", "--skip-git-repo-check", "--sandbox", "read-only",
            "--json", "--model", Route.Model, "--output-last-message", output];
        if (Effort != null) args.AddRange(["-c", $"model_reasoning_effort=\"{Effort}\""]);
        if (cli.Request.Schema != null)
        {
            var path = Path.Combine(cli.DirectoryPath, "schema.json");
            await File.WriteAllTextAsync(path, cli.Request.Schema, ct);
            args.AddRange(["--output-schema", path]);
        }

        var prompt = new StringBuilder(cli.Request.Instructions).AppendLine();
        int image = 0;
        foreach (var part in cli.Request.Parts)
        {
            if (part.ImagePath is not { } file) prompt.AppendLine(part.Text);
            else
            {
                prompt.AppendLine($"[Attached image {++image}]");
                args.AddRange(["--image", Path.GetFullPath(file)]);
            }
        }
        args.Add("-");
        var run = await cli.RunAsync(exe, args, prompt.ToString(), ct);
        var turn = CliCall.Events(run.Out).LastOrDefault(e => (string?)e["type"] == "turn.completed");
        var u = turn?["usage"];
        var text = File.Exists(output) ? await File.ReadAllTextAsync(output, ct) : "";
        return new(text, Usage: u == null ? null : new(
            (long?)u["input_tokens"], (long?)u["output_tokens"], (long?)u["cached_input_tokens"]));
    }
}
