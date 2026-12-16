using Velopack;
using Velopack.Sources;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// Updates an installed copy from the GitHub releases, only when asked: Check for updates, in the tray menu, looks for a
/// new version and asks before it downloads it, installs it and restarts. A copy run from a build isn't installed, so it
/// never updates.
/// </summary>
sealed class Updates
{
    /// <summary>The project on GitHub, where the releases are.</summary>
    public const string Repository = "https://github.com/aherrick/Herrick.AI";

    UpdateManager? manager;

    /// <summary>True for an installed copy, which can update itself.</summary>
    public bool IsInstalled => Manager() is { IsInstalled: true };
    /// <summary>The version running, such as 2.0.2, when installed.</summary>
    public string? Version => IsInstalled ? Manager()!.CurrentVersion?.ToString() : null;

    /// <summary>Looks for a newer version, without downloading it. Null when this is the newest.</summary>
    public Task<UpdateInfo?> CheckAsync() => Installed().CheckForUpdatesAsync();

    /// <summary>Downloads a version <see cref="CheckAsync"/> found, reporting the percent done.</summary>
    public Task DownloadAsync(UpdateInfo update, Action<int>? progress, CancellationToken ct) =>
        Installed().DownloadUpdatesAsync(update, progress, ct);

    /// <summary>
    /// Installs a version <see cref="DownloadAsync"/> downloaded, once this app has exited, then starts it again. Exit
    /// straight after: the installer waits only a minute.
    /// </summary>
    public void InstallAndRestart(UpdateInfo update) =>
        Installed().WaitExitThenApplyUpdates(update.TargetFullRelease, silent: true, restart: true);

    // Made when first needed. Null when Velopack can't place the app, as when it runs from a build. It reads only the
    // newest release, through GitHub's latest-release link: Velopack's GitHub source reads each of the 10 newest
    // releases, one after another, at about 3 seconds apiece.
    UpdateManager? Manager()
    {
        try { return manager ??= new UpdateManager(new SimpleWebSource(Repository + "/releases/latest/download/")); }
        catch (Exception) { return null; }
    }

    // The manager of an installed copy: one run from a build can't update.
    UpdateManager Installed() => Manager() is { IsInstalled: true } installed ? installed :
        throw new InvalidOperationException("Only an installed copy can update.");
}
