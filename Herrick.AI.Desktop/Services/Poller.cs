using Herrick.AI.Desktop.Data;
using Microsoft.Extensions.Hosting;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// Checks the allowances of the apps' connections on a timer, keeps the latest reading for the dashboard, and saves
/// it. The checks are free: none of them sends a prompt.
/// </summary>
sealed class Poller(Gateway gateway, UsageDb db, DesktopOptions options) : BackgroundService
{
    readonly SemaphoreSlim gate = new(1, 1);

    public IReadOnlyList<Availability> Latest { get; private set; } = [];
    public DateTimeOffset? CheckedAt { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Reads every allowance, or without <paramref name="refresh"/>, only those last read over a minute ago.</summary>
    public async Task CheckAsync(bool refresh, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Latest = await gateway.GetAvailabilityAsync(refresh, ct);
            CheckedAt = DateTimeOffset.UtcNow;
            Error = null;
            db.SaveLimits(Latest);
        }
        // Keep the timer running whatever goes wrong; the dashboard shows the error.
        catch (Exception e) when (e is not OperationCanceledException) { Error = "Allowance check failed: " + e.Message; }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        // A new app can bring new connections, so they're checked at once. It isn't a refresh, as two copies of an app
        // with different settings would then start every CLI again with each request.
        gateway.AppChanged += () => _ = CheckAsync(refresh: false, stopping);
        using var timer = new PeriodicTimer(options.PollInterval);
        do await CheckAsync(refresh: true, stopping);
        while (await timer.WaitForNextTickAsync(stopping));
    }
}
