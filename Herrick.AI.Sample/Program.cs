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
    var client = new HerrickAI();
    if (args is ["--quota"])
    {
        PrintAvailability(await client.GetAvailabilityAsync(refresh: true, cancel.Token));
        return 0;
    }
    if (showAttempts)
        client.OnAttempt = attempt => Console.Error.WriteLine(JsonSerializer.Serialize(attempt, JsonSerializerOptions.Web));
    else
    {
        client.OnAttemptStarting = route =>
            Console.Error.WriteLine($"[TRY] {route.Id}  {route.Model}" + (route.Metered ? "  (metered)" : ""));
        client.OnAttempt = attempt => Console.Error.WriteLine(AttemptLog.Format(attempt));
    }
    if (args.Length > 0)
    {
        var result = await client.QueryAsync(args[0], args.Skip(1), cancel.Token);
        Console.WriteLine(result.Text);
        return 0;
    }

    if (client.LogPath != null) Console.WriteLine($"Diagnostics: {client.LogPath}");
    if (client.FetchQuota) PrintAvailability(await client.GetAvailabilityAsync(ct: cancel.Token));
    Console.WriteLine("Herrick.AI | Each prompt starts fresh. Press Enter on an empty line to exit.");
    while (!cancel.IsCancellationRequested)
    {
        Console.Write("> ");
        var prompt = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(prompt)) break;
        try
        {
            var answer = await client.QueryAsync(prompt, cancel.Token);
            Console.WriteLine($"[{answer.Provider}] {answer.Text}");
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

static void PrintAvailability(IReadOnlyList<Availability> connections)
{
    foreach (var connection in connections)
    {
        var line = $"{connection.Route.Id,-20} {connection.Status}";
        if (connection.RetryAt is { } retry) line += $" until {retry.ToLocalTime():MMM d, HH:mm}";
        Console.WriteLine(line);
        foreach (var limit in connection.Limits) Console.WriteLine("    " + AttemptLog.Format(limit));
    }
}
