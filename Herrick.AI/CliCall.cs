using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Herrick.AI;

internal sealed class CliCall(Request request, Settings settings, TimeProvider clock) : IDisposable
{
    DirectoryInfo? directory;
    public string DirectoryPath => (directory ??= Directory.CreateTempSubdirectory("herrick-ai-")).FullName;
    public Request Request => request;
    public DateTimeOffset Now => clock.GetUtcNow();
    public DateTimeOffset Later => clock.GetUtcNow().AddSeconds(settings.CooldownSeconds);
    public TimeSpan Timeout => TimeSpan.FromSeconds(settings.TimeoutSeconds);

    public void Dispose()
    {
        try { directory?.Delete(true); } catch (IOException) { }
    }

    public string TextPrompt()
    {
        var prompt = new StringBuilder();
        foreach (var part in request.Parts) prompt.AppendLine(part.Text);
        if (request.Schema != null) prompt.AppendLine("Return only JSON matching this schema.").AppendLine(request.Schema);
        return prompt.ToString();
    }

    public static IEnumerable<JsonNode> Events(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.StartsWith('{') && JsonNode.Parse(line) is { } item)
                yield return item;
    }

    static string ResolveExecutable(string exe)
    {
        // Visual Studio can have an older PATH when a CLI was installed after the IDE started.
        if (!OperatingSystem.IsWindows() || Path.GetFileName(exe) != exe) return exe;
        var name = Path.HasExtension(exe) ? exe : exe + ".exe";
        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User })
        {
            var path = Environment.GetEnvironmentVariable("PATH", scope) ?? "";
            foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var folder = Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"'));
                if (!Path.IsPathFullyQualified(folder)) continue;
                var candidate = Path.Combine(folder, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return exe;
    }

    ProcessStartInfo StartInfo(string exe, List<string> args)
    {
        var start = new ProcessStartInfo(ResolveExecutable(exe))
        {
            WorkingDirectory = DirectoryPath, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var name in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "OPENAI_BASE_URL",
            "GEMINI_API_KEY", "GOOGLE_API_KEY", "XAI_API_KEY", "GROK_API_KEY" }
            .Concat(settings.KeyVariables))
            start.Environment.Remove(name);
        return start;
    }

    public Process StartProcess(string exe, List<string> args) =>
        Process.Start(StartInfo(exe, args)) ?? throw new Miss("CLI not found", Later);

    public async Task<JsonNode> ReadCodexQuotaAsync(string exe, CancellationToken ct)
    {
        using var p = Process.Start(StartInfo(exe, ["app-server", "--listen", "stdio://"]))
            ?? throw new Miss("CLI not found");
        var stderr = p.StandardError.ReadToEndAsync(ct);
        try
        {
            async Task Send(object message)
            {
                await p.StandardInput.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(message).AsMemory(), ct);
                await p.StandardInput.FlushAsync(ct);
            }
            async Task<JsonNode> Receive(int id)
            {
                while (await p.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    var message = JsonNode.Parse(line);
                    if (message?["id"]?.ToString() != id.ToString()) continue;
                    if (message["error"] != null) throw new Miss("Codex quota request failed");
                    return message["result"] ?? throw new Miss("missing Codex quota result");
                }
                throw new Miss("Codex quota server disconnected");
            }
            await Send(new { id = 1, method = "initialize", @params = new
                { clientInfo = new { name = "herrick-ai", title = "Herrick.AI", version = "1.0.0" } } });
            await Receive(1);
            await Send(new { method = "initialized" });
            await Send(new { id = 2, method = "account/rateLimits/read" });
            return await Receive(2);
        }
        finally
        {
            if (!p.HasExited) try { p.Kill(true); } catch (InvalidOperationException) { }
            try { await stderr; } catch (OperationCanceledException) { }
        }
    }

    public async Task<(string Out, string Err)> RunAsync(string exe, List<string> args, string stdin, CancellationToken ct)
    {
        using var p = Process.Start(StartInfo(exe, args)) ?? throw new Miss("CLI not found", Later);
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            if (stdin.Length > 0) await p.StandardInput.WriteAsync(stdin.AsMemory(), ct);
            p.StandardInput.Close();
            await p.WaitForExitAsync(ct);
            string result = await stdout, err = await stderr;
            if (p.ExitCode != 0)
            {
                bool limited = new[] { "usage limit", "rate limit", "quota", "rate_limit", "429" }
                    .Any(s => (err + result).Contains(s, StringComparison.OrdinalIgnoreCase));
                throw new Miss(limited ? "CLI limit" : $"CLI exit {p.ExitCode}", Later);
            }
            return (result, err);
        }
        finally { if (!p.HasExited) try { p.Kill(true); } catch (InvalidOperationException) { } }
    }
}
