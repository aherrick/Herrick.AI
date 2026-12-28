using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Herrick.AI.Desktop.Services;

/// <summary>A plan that a coding agent on this PC is signed in to, and what's left of it.</summary>
/// <param name="Tool">"Claude", "Codex" or "Copilot".</param>
/// <param name="Account">The Claude account, or null for Codex and Copilot.</param>
/// <param name="Limits">Empty when it isn't installed or signed in, or didn't answer.</param>
/// <param name="Login">Who the Claude account is signed in as, and its plan.</param>
/// <param name="SameAs">The Claude account before it with the same login, if there is one. They share one allowance.</param>
/// <param name="ApiCredit">The API credit that comes with the Claude plan, when there's a key to read what was spent.</param>
/// <param name="Resets">The free resets saved up on the plan. Only Codex reports them.</param>
sealed record Plan(string Tool, string? Account, IReadOnlyList<Limit> Limits, ClaudeLogin? Login = null, string? SameAs = null,
    ApiCredit? ApiCredit = null, SavedResets? Resets = null);

/// <summary>
/// What's left on each plan that the coding sessions here use, whether or not an app sends prompts to it. The checks are
/// free: none of them sends a prompt.
/// </summary>
sealed class Plans(DesktopOptions options)
{
    // Herrick.AI checks these two itself. A connection needs a model, though no prompt is ever sent to these.
    readonly Dictionary<string, HerrickAI> others = new()
    {
        ["Codex"] = new(new Settings { OpenAI = new("none", Cli: [new()]) }),
        ["Copilot"] = new(new Settings { Copilot = new("none", Cli: [new()]) })
    };
    readonly SemaphoreSlim gate = new(1, 1);
    IReadOnlyList<Plan> latest = [];
    DateTimeOffset checkedAt;

    /// <summary>
    /// The last reading. A new one is taken first when it's as old as the poll interval, when you've signed in to a Claude
    /// account since, or to refresh it.
    /// </summary>
    public async Task<(IReadOnlyList<Plan> Plans, DateTimeOffset CheckedAt)> Read(bool refresh)
    {
        await gate.WaitAsync();
        try
        {
            if (refresh || DateTimeOffset.UtcNow - checkedAt >= options.PollInterval || !HasEveryLogin())
            {
                latest = await Task.WhenAll(ClaudeAccount.All().Select(Claude)
                    .Concat(others.Keys.Select(tool => Other(tool, refresh: true))));
                checkedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                // Right after a restart, these CLIs can take longer to start than Herrick.AI waits for them. So one that
                // reported nothing is asked again before the rest are, though not within a minute.
                latest = await Task.WhenAll(latest.Select(plan => others.ContainsKey(plan.Tool) && plan.Limits.Count == 0
                    ? Other(plan.Tool, refresh: false) : Task.FromResult(plan)));
            }
            return (latest, checkedAt);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<Plan> Other(string tool, bool refresh)
    {
        var reading = (await others[tool].GetAvailabilityAsync(refresh)).Single();
        return new Plan(tool, null, reading.Limits, Resets: reading.Resets);
    }

    // Whether the last reading is of the Claude accounts as they are now. It isn't when you've just added one.
    bool HasEveryLogin() => latest.Where(plan => plan.Tool == "Claude").Select(plan => (plan.Account, plan.Login))
        .SequenceEqual(ClaudeAccount.All().Select(account => ((string?)account.Name, account.Login)));

    // Claude Code has no command for this, so it's asked the way its VS Code extension asks. That request is marked as
    // experimental, so an update can change it.
    async Task<Plan> Claude(ClaudeAccount account)
    {
        var start = new ProcessStartInfo("claude", ["-p", "--input-format", "stream-json", "--output-format", "stream-json",
            "--verbose", "--no-session-persistence", "--strict-mcp-config", "--setting-sources", ""])
        {
            WorkingDirectory = options.Folder, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.Environment["CLAUDE_CONFIG_DIR"] = account.Home;
        // As it is before the check, so that one you sign in to meanwhile is checked again.
        var login = account.Login;
        var credit = ApiCredit.Read(account);
        using var process = new Process { StartInfo = start };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var answer = "";
        try
        {
            process.Start();
            // It answers and exits once its input ends. Stopped before that, it would leave its lock files behind.
            await process.StandardInput.WriteLineAsync(
                """{"type":"control_request","request_id":"1","request":{"subtype":"get_usage","skip_behaviors":true}}""");
            process.StandardInput.Close();
            answer = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
        }
        // It isn't installed, or it stopped before it read the request.
        catch (Exception e) when (e is Win32Exception or IOException)
        {
        }
        var usage = answer.Split('\n').Select(line => Sessions.Parse(line)?["response"]?["response"]?["rate_limits"])
            .OfType<JsonNode>().FirstOrDefault();
        return new Plan("Claude", account.Name, [.. Windows(usage), .. Credits(usage)], login, account.SameAs, await credit);
    }

    // What one model can use of the week, such as half of it for Fable, comes out of that same week. So it's listed only
    // once it has been used and would run out before the week does, and then in percent of the week too.
    static IEnumerable<Limit> Windows(JsonNode? usage)
    {
        List<Limit> windows = [.. (usage?["limits"] as JsonArray ?? []).OfType<JsonNode>().Select(Window)];
        var week = windows.Find(window => window.Name == "7-day")?.Remaining ?? 100;
        var shares = (usage?["weekly_scoped_shares"] as JsonArray ?? []).OfType<JsonNode>().ToLookup(
            share => (int?)share["limit_index"],
            share => (double?)share["allowance_percent_of_weekly"] - (double?)share["used_percent_of_weekly"]);
        return windows
            .Select((window, i) => window with { Remaining = shares[i].FirstOrDefault() ?? window.Remaining })
            .Where((window, i) => !window.Name.Contains(' ') || windows[i].Remaining < 100 && window.Remaining < week);
    }

    // The credits you can buy to go on with once the plan runs out. Claude Code always says when they're used up, but how
    // many are left only sometimes.
    static Limit[] Credits(JsonNode? usage) =>
        (string?)usage?["extra_usage"]?["disabled_reason"] == "out_of_credits" ? [new("usage credits", 0, LimitUnit.Credits)]
        : usage?["spend"]?["balance"] is JsonObject balance && (double?)balance["amount_minor"] is { } left
            ? [new("usage credits", left / Math.Pow(10, (int?)balance["exponent"] ?? 0), LimitUnit.Credits)]
        : [];

    // Named as Herrick.AI names every plan's windows: 5-hour, 7-day, and 7-day opus for one model's week.
    static Limit Window(JsonNode limit)
    {
        var name = (string?)limit["group"] switch
        {
            "session" => "5-hour",
            "weekly" => "7-day",
            var other => other ?? "plan"
        };
        return new((string?)limit["scope"]?["model"]?["display_name"] is { } model ? $"{name} {model.ToLowerInvariant()}" : name,
            100 - ((double?)limit["percent"] ?? 0), LimitUnit.Percent, (DateTimeOffset?)limit["resets_at"]);
    }
}
