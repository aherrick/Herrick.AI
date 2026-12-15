using Herrick.AI.Desktop.Data;
using Microsoft.Extensions.Hosting;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// Checks every connection's allowance on a timer, keeps the latest reading for the dashboard and the tray, and saves
/// it. The checks are free: none of them sends a prompt.
/// </summary>
sealed class Poller(Gateway gateway, UsageDb db, DesktopOptions options) : BackgroundService
{
    readonly SemaphoreSlim gate = new(1, 1);

    public IReadOnlyList<Availability> Latest { get; private set; } = [];
    public DateTimeOffset? CheckedAt { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Raised after each check, on the thread that ran it.</summary>
    public event Action? Checked;

    public async Task CheckAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            Latest = await gateway.Client.GetAvailabilityAsync(refresh: true, ct);
            CheckedAt = DateTimeOffset.UtcNow;
            Error = null;
            db.SaveLimits(Latest);
        }
        // Keep the timer running whatever goes wrong; the dashboard and tray show the error.
        catch (Exception e) when (e is not OperationCanceledException) { Error = "Allowance check failed: " + e.Message; }
        finally { gate.Release(); }
        Checked?.Invoke();
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        // Saved settings can bring new connections, so they're checked at once.
        gateway.SettingsSaved += error => { if (error == null) _ = CheckAsync(stopping); };
        using var timer = new PeriodicTimer(options.PollInterval);
        do await CheckAsync(stopping);
        while (await timer.WaitForNextTickAsync(stopping));
    }
}
