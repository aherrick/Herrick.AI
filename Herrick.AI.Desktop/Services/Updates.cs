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

    /// <summary>The manager of an installed copy, which can update itself. Null for a copy run from a build.</summary>
    public UpdateManager? Installed => Manager() is { IsInstalled: true } installed ? installed : null;
    /// <summary>The version running, such as 2.0.2, when installed.</summary>
    public string? Version => Installed?.CurrentVersion?.ToString();

    // Made when first needed. Null when Velopack can't place the app, as when it runs from a build. It reads only the
    // newest release, through GitHub's latest-release link: Velopack's GitHub source reads each of the 10 newest
    // releases, one after another, at about 3 seconds apiece.
    UpdateManager? Manager()
    {
        try { return manager ??= new UpdateManager(new SimpleWebSource(Repository + "/releases/latest/download/")); }
        catch (Exception) { return null; }
    }
}
