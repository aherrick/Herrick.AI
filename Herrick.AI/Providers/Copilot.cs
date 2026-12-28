using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// The GitHub Copilot CLI signed in to a Copilot plan. Each prompt runs over ACP in a fresh session with no tools, so
/// its answer streams as it is written, images included. Copilot runs in a temporary home of its own, with only your
/// sign-in copied in, so prompts stay out of your Copilot sessions, plugins and memories. Its headless server reads
/// the plan's monthly allowance for free, and without the CLI, so does the Copilot inside VS Code. A home is the Copilot
/// folder that holds another account's sign-in.
/// </summary>
internal sealed class CopilotCli(Route route) : Provider(route), IQuotaCheck
{
    // Any of these signs Copilot in ahead of a stored login.
    static readonly string[] Tokens = ["COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"];

    string Exe => CliPath ?? "copilot";

    public override Task<Reply> SendAsync(Call call, CancellationToken ct) => Acp.QueryAsync(call, new(Exe,
        ["--acp", "--stdio", "--no-auto-update", "--no-custom-instructions", "--disable-builtin-mcps",
         "--available-tools="],
        Model, ThoughtLevel: Effort, Streams: true, Environment: Isolated(call)), ct);

    public async Task<Quota?> ReadQuotaAsync(Call call, CancellationToken ct)
    {
        var home = Isolated(call);
        try { return await ReadQuotaAsync(Exe, call, home, ct); }
        // The CLI isn't there, or it's the copilot that VS Code puts on the PATH, which only starts the CLI.
        catch (Exception e) when (CliPath == null && e is Miss or IOException or Win32Exception)
        {
            if (InVsCode() is not { } runtime) throw;
            return await ReadQuotaAsync(runtime, call, home, ct);
        }
    }

    /// <summary>
    /// The newest runtime that VS Code or VS Code Insiders has for its own Copilot, or null. It takes no prompts, and VS
    /// Code keeps its sign-in to itself, so it needs the GitHub CLI's. It's looked for only on Windows.
    /// </summary>
    static string? InVsCode()
    {
        try
        {
            // The command is in VS Code's bin folder. Beside that is a folder for the version, named after its commit.
            return new[] { "code.cmd", "code-insiders.cmd" }
                .Select(command => Path.GetDirectoryName(Path.GetDirectoryName(Call.OnPath(command))))
                .OfType<string>()
                .SelectMany(folder => Directory.EnumerateDirectories(folder))
                .Select(version => Path.Combine(version, "resources", "app", "node_modules.asar.unpacked", "@microsoft"))
                .Where(Directory.Exists)
                .SelectMany(sdk => Directory.EnumerateFiles(sdk, "copilot-runtime.exe", SearchOption.AllDirectories))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static async Task<Quota?> ReadQuotaAsync(string exe, Call call, Dictionary<string, string> home, CancellationToken ct)
    {
        using var process = call.Start(exe, ["--headless", "--no-auto-update", "--stdio"], home);
        // Drain stderr so the server cannot stall on a full pipe.
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            var request = """{"jsonrpc":"2.0","id":1,"method":"account.getQuota"}"""u8.ToArray();
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {request.Length}\r\n\r\n"), ct);
            await input.WriteAsync(request, ct);
            await input.FlushAsync(ct);
            JsonNode? reply;
            do reply = await ReadMessageAsync(process.StandardOutput.BaseStream, ct);
            while (reply?["id"]?.ToString() != "1" || reply["method"] != null);

            // Chat and completions are unlimited on paid plans. Everything else spends the monthly allowance.
            var premium = reply["result"]?["quotaSnapshots"]?["premium_interactions"];
            if (premium == null || (bool?)premium["isUnlimitedEntitlement"] == true ||
                premium["remainingPercentage"].Double() is not { } left) return null;
            // Usage-based billing counts AI credits, a cent each. Without it, these are numbers of requests.
            decimal? Usd(double? credits) => (bool?)premium["tokenBasedBilling"] == true ? (decimal?)credits / 100 : null;
            // An account that allows paid overage keeps answering once the allowance runs out, and bills for it.
            return new([new("1-month", Math.Round(Math.Clamp(left, 0, 100), 2), LimitUnit.Percent,
                Limit.ParseReset((string?)premium["resetDate"], call.Now),
                UsedUsd: Usd(premium["usedRequests"].Double() + (premium["overage"].Double() ?? 0)),
                BudgetUsd: Usd(premium["entitlementRequests"].Double()))],
                Overage: (bool?)premium["overageAllowedWithExhaustedQuota"] == true);
        }
        finally
        {
            Call.Stop(process);
            try { await stderr; } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        }
    }

    /// <summary>
    /// A temporary Copilot home in the call's folder, deleted with it. It holds a copy of Copilot's own record of who
    /// is signed in, from the route's home or else your own, whose token stays in the system's credential store, and
    /// turns memories and plugins off.
    /// </summary>
    Dictionary<string, string> Isolated(Call call)
    {
        var mine = Home ?? (Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } set ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot"));
        var record = Path.Combine(mine, "config.json");
        var signedIn = File.Exists(record) && File.ReadAllText(record).Contains("loggedInUsers", StringComparison.Ordinal);
        if (!signedIn && !(Home == null && GitHubCliSignedIn()) &&
            Tokens.All(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
        {
            throw new Miss("Copilot login required", call.Later);
        }
        var home = Directory.CreateDirectory(Path.Combine(call.Folder, "copilot-home")).FullName;
        if (signedIn) File.Copy(record, Path.Combine(home, "config.json"));
        File.WriteAllText(Path.Combine(home, "settings.json"), """{"memory":false}""");
        return new() { ["COPILOT_HOME"] = home, ["COPILOT_AUTO_UPDATE"] = "false", ["COPILOT_PLUGIN_DIR_ONLY"] = "true" };
    }

    // Without a sign-in of its own, Copilot uses the GitHub CLI's, which lists its accounts in hosts.yml. That's your
    // own account, so a home, which is for another account, still needs its own sign-in.
    static bool GitHubCliSignedIn()
    {
        var folder = Environment.GetEnvironmentVariable("GH_CONFIG_DIR") is { Length: > 0 } set ? set
            : OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GitHub CLI")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "gh");
        var hosts = Path.Combine(folder, "hosts.yml");
        return File.Exists(hosts) && File.ReadAllText(hosts).Contains("github.com", StringComparison.Ordinal);
    }

    /// <summary>One message from the headless server: headers, a blank line, then Content-Length bytes of JSON.</summary>
    static async Task<JsonNode?> ReadMessageAsync(Stream stream, CancellationToken ct)
    {
        var length = -1;
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new Miss("Copilot server disconnected", null);
            if (one[0] == '\r') continue;
            if (one[0] != '\n')
            {
                line.Append((char)one[0]);
                continue;
            }
            if (line.Length == 0) break;
            var header = line.ToString();
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            line.Clear();
        }
        if (length < 0) throw new Miss("unexpected Copilot response");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        return JsonNode.Parse(body);
    }
}
