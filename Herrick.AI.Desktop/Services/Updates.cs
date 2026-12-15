using Microsoft.Extensions.Hosting;
using Velopack;
using Velopack.Sources;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// Keeps an installed copy up to date from the GitHub releases. It looks for a new version when the app starts and every
/// 6 hours, and downloads it, to install the next time the app starts. Check for updates, in the tray menu, does it all
/// at once: look, download, install and restart. A copy run from a build isn't installed, so it never updates.
/// </summary>
sealed class Updates : BackgroundService
{
    /// <summary>The project on GitHub, where the releases are.</summary>
    public const string Repository = "https://github.com/aherrick/Herrick.AI";

    readonly SemaphoreSlim gate = new(1, 1);
    UpdateManager? manager;

    /// <summary>The version that is downloaded and waiting to be installed, if any.</summary>
    public VelopackAsset? Ready { get; private set; }
    /// <summary>Raised once the timed check has downloaded a new version, on the thread that downloaded it.</summary>
    public event Action? Downloaded;
    /// <summary>True for an installed copy, which can update itself.</summary>
    public bool IsInstalled => Manager() is { IsInstalled: true };
    /// <summary>The version running, such as 2.0.2, when installed.</summary>
    public string? Version => IsInstalled ? Manager()!.CurrentVersion?.ToString() : null;

    /// <summary>
    /// Looks for a newer version and downloads it, reporting the percent done, or returns the one already waiting.
    /// Null when this is the newest. One check runs at a time.
    /// </summary>
    public async Task<VelopackAsset?> DownloadAsync(Action<int>? progress, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (Ready != null) return Ready;
            var updates = Manager() ?? throw new InvalidOperationException("Only an installed copy can update.");
            if (await updates.CheckForUpdatesAsync() is not { } update) return null;
            await updates.DownloadUpdatesAsync(update, progress, ct);
            return Ready = update.TargetFullRelease;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Installs the waiting version once this app has exited, then starts it again. Exit straight after: the installer
    /// waits only a minute.
    /// </summary>
    public void InstallAndRestart()
    {
        if (Ready != null) Manager()?.WaitExitThenApplyUpdates(Ready, silent: true, restart: true);
    }

    // Made when first needed. Null when Velopack can't place the app, as when it runs from a build.
    UpdateManager? Manager()
    {
        try { return manager ??= new UpdateManager(new GithubSource(Repository, null, false)); }
        catch (Exception) { return null; }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!IsInstalled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try
            {
                if (await DownloadAsync(null, stopping) != null)
                {
                    Downloaded?.Invoke();
                    return;
                }
            }
            // Offline, or GitHub is busy: look again next time. A failed check must never stop the app.
            catch (Exception e) when (e is not OperationCanceledException) { }
        }
        while (await timer.WaitForNextTickAsync(stopping));
    }
}
