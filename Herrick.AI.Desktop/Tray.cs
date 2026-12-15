using System.ComponentModel;
using System.Diagnostics;
using Herrick.AI.Desktop.Services;
using Microsoft.Win32;

namespace Herrick.AI.Desktop;

/// <summary>
/// The tray icon. Click it for the dashboard; right-click for the version, to edit settings, start with Windows, update
/// or exit.
/// </summary>
sealed class Tray : ApplicationContext
{
    readonly NotifyIcon icon;

    public Tray(DesktopOptions options, Gateway gateway, Poller poller, Updates updates)
    {
        var menu = new ContextMenuStrip();
        // Creating the first control installs the UI thread's context. News from the services is posted to it.
        var ui = SynchronizationContext.Current!;
        icon = new NotifyIcon { Icon = AppIcon(), Text = "Herrick.AI", ContextMenuStrip = menu, Visible = true };
        // The version running, which opens the project on GitHub. A copy run from a build has none.
        menu.Items.Add(updates.Version is { } running ? $"Herrick.AI v{running}" : "Herrick.AI (build)", null,
            (_, _) => Shell.Open(Updates.Repository));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open dashboard", null, (_, _) => Shell.Open(options.Url));
        // ai.json applies as soon as it's saved. The balloon says so, or what's wrong: then the last good settings stay.
        menu.Items.Add("Edit settings", null, (_, _) => Shell.Open(gateway.SettingsPath));
        gateway.SettingsSaved += error => ui.Post(_ =>
        {
            if (error == null) icon.ShowBalloonTip(3000, "Herrick.AI", "Settings applied.", ToolTipIcon.Info);
            else icon.ShowBalloonTip(5000, "Herrick.AI", "ai.json was not applied: " + error.Message, ToolTipIcon.Error);
        }, null);
        menu.Items.Add("Open data folder", null, (_, _) => Shell.Open(options.Folder));
        menu.Items.Add(new ToolStripSeparator());
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = StartWithWindows.IsOn };
        startup.Click += (_, _) => Toggle(startup);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        // Looks for a new version and asks before it downloads it, installs it and restarts. Once the timed check has
        // downloaded one, it says so, and installs it at once.
        var update = new ToolStripMenuItem(UpdateText(updates));
        update.Click += async (_, _) => await UpdateAsync(update, updates, ui);
        menu.Items.Add(update);
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Shell.Open(options.Url); };
        poller.Checked += () => ui.Post(_ => icon.Text = Summary(poller), null);
        updates.Downloaded += () => ui.Post(_ =>
        {
            if (updates.Ready is not { } version || !update.Enabled) return;
            update.Text = UpdateText(updates);
            icon.ShowBalloonTip(5000, "Herrick.AI", $"Version {version.Version} is ready. It installs the next time " +
                "Herrick.AI starts, or choose Restart to update.", ToolTipIcon.Info);
        }, null);
    }

    static string UpdateText(Updates updates) =>
        updates.Ready is { } version ? $"Restart to update to {version.Version}" : "Check for updates";

    // A version the timed check downloaded installs at once, as the menu says. Otherwise this looks: a new version is
    // offered in a dialog, and a notification says when this one is up to date. Installing exits for the installer,
    // which starts the new version.
    async Task UpdateAsync(ToolStripMenuItem update, Updates updates, SynchronizationContext ui)
    {
        if (!updates.IsInstalled)
        {
            icon.ShowBalloonTip(5000, "Herrick.AI", "Only an installed copy updates itself. This one runs from a build.",
                ToolTipIcon.Info);
            return;
        }
        update.Enabled = false;
        try
        {
            if (updates.Ready == null)
            {
                update.Text = "Checking for updates…";
                if (await updates.CheckAsync() is not { } found)
                {
                    icon.ShowBalloonTip(5000, "Herrick.AI", $"Herrick.AI {updates.Version} is up to date.", ToolTipIcon.Info);
                    return;
                }
                var version = found.TargetFullRelease.Version;
                if (!AskToUpdate(version.ToString(), updates.Version)) return;
                icon.ShowBalloonTip(5000, "Herrick.AI", $"Downloading {version}. Herrick.AI restarts when it's done.",
                    ToolTipIcon.Info);
                await updates.DownloadAsync(found, percent => ui.Post(_ => update.Text = $"Downloading… {percent}%", null),
                    CancellationToken.None);
            }
            update.Text = $"Updating to {updates.Ready!.Version}…";
            updates.InstallAndRestart();
            ExitThread();
        }
        catch (Exception e)
        {
            icon.ShowBalloonTip(5000, "Herrick.AI", "Herrick.AI could not update: " + e.Message, ToolTipIcon.Warning);
        }
        finally
        {
            update.Text = UpdateText(updates);
            update.Enabled = true;
        }
    }

    // The Windows dialog that offers a new version. True to download and install it.
    static bool AskToUpdate(string available, string? running)
    {
        var download = new TaskDialogButton("Download and install");
        var page = new TaskDialogPage
        {
            Caption = "Herrick.AI",
            Heading = $"Herrick.AI {available} is available",
            Text = $"You have {running}. Herrick.AI closes and starts again to finish the update.",
            Icon = TaskDialogIcon.Information,
            Buttons = { download, TaskDialogButton.Cancel },
            DefaultButton = download,
        };
        return TaskDialog.ShowDialog(page) == download;
    }

    void Toggle(ToolStripMenuItem startup)
    {
        try
        {
            StartWithWindows.Set(!startup.Checked);
            startup.Checked = StartWithWindows.IsOn;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            icon.ShowBalloonTip(5000, "Herrick.AI", "Start with Windows was not changed: " + e.Message, ToolTipIcon.Error);
        }
    }

    static string Summary(Poller poller) => poller.Error != null
        ? "Herrick.AI: the allowance check failed"
        : $"Herrick.AI: {poller.Latest.Count(a => a.IsAvailable)} of {poller.Latest.Count} connections available";

    protected override void ExitThreadCore()
    {
        icon.Visible = false;
        icon.Dispose();
        base.ExitThreadCore();
    }

    // The exe's own icon, at the size the taskbar shows icons, which grows with the display's scale.
    static Icon AppIcon()
    {
        using var stream = typeof(Tray).Assembly.GetManifestResourceStream("icon.ico")!;
        return new Icon(stream, SystemInformation.SmallIconSize);
    }
}

/// <summary>
/// Whether Windows starts the app when you sign in: a value under the current user's Run key that names this exe. It
/// needs no administrator, and only this user gets it. After the exe moves, turn it off and on again.
/// </summary>
static class StartWithWindows
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Herrick.AI";
    static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(Name, Command);
        else key.DeleteValue(Name, throwOnMissingValue: false);
    }
}

/// <summary>Opens a page, file or folder the way Explorer would.</summary>
static class Shell
{
    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception e)
        {
            MessageBox.Show($"Cannot open {target}.\n\n{e.Message}", "Herrick.AI", MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }
}
