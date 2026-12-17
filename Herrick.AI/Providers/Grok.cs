using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>xAI's API, which speaks the Responses protocol.</summary>
internal sealed class GrokApi(Route route) : ResponsesApi(route, "https://api.x.ai/v1/responses");

/// <summary>
/// Grok Build's CLI signed in with xAI. Text prompts run one turn with tools denied; prompts with images go over ACP.
/// Its usage command reads the allowance for free. A home is Grok's own folder, GROK_HOME, which holds another
/// account's sign-in.
/// </summary>
internal sealed class GrokCli(Route route) : Provider(route), IQuotaCheck
{
    string Exe => CliPath ?? "grok";
    string Folder => Home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
    string[] EffortArgs => Effort == null ? [] : ["--effort", Effort];

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        if (call.Prompt.HasImages)
            return await Acp.QueryAsync(call, new(Exe,
                ["--no-memory", "--tools", "read_file", "--deny", "Write(*)", "--deny", "Bash(*)", "--max-turns", "4",
                 .. EffortArgs, "agent", "stdio"],
                Model, AttachmentCache: Path.Combine(Folder, "agent-host", "projects"), Environment: HomeIn("GROK_HOME")), ct);
        var file = Path.Combine(call.Folder, "input.txt");
        await File.WriteAllTextAsync(file, call.TextPrompt(), ct);
        List<string> args = ["--no-memory", "--model", Model, .. EffortArgs];
        if (call.Prompt.Schema != null) args.AddRange(["--json-schema", call.Prompt.Schema]);
        args.AddRange(["--prompt-file", file, "--output-format", "json", "--max-turns", "1",
            "--tools", "read_file", "--deny", "Read(*)"]);
        var (output, _) = await call.RunAsync(Exe, args, "", ct, HomeIn("GROK_HOME"));
        var doc = JsonNode.Parse(output) as JsonObject ?? throw new Miss("unexpected Grok response");
        if (doc["is_error"]?.ToString() == "true") throw new Miss("Grok CLI error", call.Later);
        var u = doc["usage"] as JsonObject;
        var outputTokens = u?["output_tokens"].Long();
        return new((string?)doc["result"] ?? (string?)doc["text"] ?? "", Usage: u == null ? null : new(
            u["total_tokens"].Long() - outputTokens ?? u["input_tokens"].Long(), outputTokens,
            u["cache_read_input_tokens"].Long(), ThinkingTokens: u["reasoning_tokens"].Long()));
    }

    public async Task<Quota?> ReadQuotaAsync(Call call, CancellationToken ct)
    {
        var (output, _) = await call.RunAsync(Exe, ["usage", "--json"], "", ct, HomeIn("GROK_HOME"));
        var doc = JsonNode.Parse(output);
        if (doc?["usedPercent"].Double() is not { } used || used is < 0 or > 100) return null;
        // With pay-as-you-go on, Grok keeps answering after the plan runs out and bills the overage.
        return new([new("plan", 100 - used, LimitUnit.Percent, Limit.ParseReset(doc["resetsAt"]?.ToString(), call.Now))],
            Overage: doc["payAsYouGo"]?["mode"]?.ToString() == "enabled");
    }
}
