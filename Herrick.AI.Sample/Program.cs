using Herrick.AI;
using System.Text.Json;

// The offline checks use this same executable as a stand-in for a signed-in CLI.
if (Environment.GetEnvironmentVariable("HERRICK_AI_FIXTURE") == "offline-test")
    return await Checks.FakeCli(args);

if (args is ["--test"])
    return await Checks.Run();

var showAttempts = args is ["--live", ..];
if (showAttempts) args = args[1..];
if (!showAttempts && args is not ["--quota"] && args.Length > 0 && args[0].StartsWith('-'))
{
    Console.Error.WriteLine("Run without arguments for a prompt, or use --quota, --test or [--live] \"your prompt\" [image.jpg ...]");
    return 2;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; cancel.Cancel(); };
try
{
    var client = AiClient.Load();
    if (args is ["--quota"])
    {
        var usage = await client.GetCodexUsageAsync(refresh: true, ct: cancel.Token);
        Console.WriteLine(JsonSerializer.Serialize(usage, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }
    if (showAttempts)
        client.Log = attempt => Console.Error.WriteLine(JsonSerializer.Serialize(attempt, JsonSerializerOptions.Web));
    else
    {
        client.OnAttemptStarting = route => Console.Error.WriteLine($"[TRY] {route.Id}  {route.Model}  ({route.Funding})");
        client.Log = attempt => Console.Error.WriteLine(AttemptLog.Format(attempt));
    }
    if (args.Length > 0)
    {
        var result = await client.QueryAsync(args[0], args.Skip(1), cancel.Token);
        Console.WriteLine(result.Data);
        return 0;
    }

    if (client.LogPath != null) Console.WriteLine($"Diagnostics: {client.LogPath}");
    if (client.FetchQuota)
    {
        try
        {
            var quota = await client.GetCodexUsageAsync(ct: cancel.Token);
            Console.WriteLine($"Codex plan {quota.PlanType ?? "unknown"} | Credits {quota.Credits?.Balance ?? "not reported"}");
            foreach (var (name, window) in new[] { ("Primary", quota.Primary), ("Secondary", quota.Secondary) })
                if (window != null)
                    Console.WriteLine($"  {name} ({window.WindowDurationMins} min) {window.RemainingPercent:0.##}% remaining | resets {window.ResetsAt?.ToLocalTime():MMM d, yyyy HH:mm:ss zzz}");
        }
        catch (Exception) when (!cancel.IsCancellationRequested) { Console.Error.WriteLine("Codex quota unavailable."); }
    }
    Console.WriteLine("Herrick.AI | Each prompt starts fresh. Press Enter on an empty line to exit.");
    while (!cancel.IsCancellationRequested)
    {
        Console.Write("> ");
        var prompt = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(prompt)) break;
        try
        {
            var answer = await client.QueryAsync(prompt, cancel.Token);
            Console.WriteLine($"[{answer.Provider}] {answer.Data}");
        }
        catch (UnavailableException e)
        {
            Console.Error.WriteLine(e.Attempts.Count == 0 ? e.Message : "No provider succeeded.");
        }
        if (client.LogError != null) Console.Error.WriteLine(client.LogError);
    }
    return 0;
}
catch (UnavailableException e)
{
    Console.Error.WriteLine($"No route succeeded. {e.Message}");
    if (e.RetryAt is { } retry) Console.Error.WriteLine($"Earliest known retry {retry:O}");
    return 1;
}
catch (OperationCanceledException) { return 130; }
catch (Exception e) when (e is IOException or ArgumentException or JsonException or InvalidOperationException
    or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}
