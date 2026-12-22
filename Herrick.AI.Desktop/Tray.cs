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
        var name = updates.Version is { } running ? $"Herrick.AI v{running}" : "Herrick.AI (build)";
        menu.Items.Add(name, null, (_, _) => Shell.Open(Updates.Repository));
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
        var update = new ToolStripMenuItem("Check for updates");
        update.Click += async (_, _) => await UpdateAsync(update, updates, ui);
        menu.Items.Add(update);
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Shell.Open(options.Url); };
        poller.Checked += () => ui.Post(_ => icon.Text = Summary(name, poller.Error, poller.Latest), null);
    }

    // Looks for a new version. A notification says when this one is up to date; a new one is offered in a dialog, then
    // downloaded and installed. Installing exits for the installer, which starts the new version.
    async Task UpdateAsync(ToolStripMenuItem update, Updates updates, SynchronizationContext ui)
    {
        if (updates.Installed is not { } manager)
        {
            icon.ShowBalloonTip(5000, "Herrick.AI", "Only an installed copy updates itself. This one runs from a build.",
                ToolTipIcon.Info);
            return;
        }
        update.Enabled = false;
        try
        {
            update.Text = "Checking for updates…";
            if (await manager.CheckForUpdatesAsync() is not { } found)
            {
                icon.ShowBalloonTip(5000, "Herrick.AI", $"Herrick.AI {updates.Version} is up to date.", ToolTipIcon.Info);
                return;
            }
            var version = found.TargetFullRelease.Version;
            if (!AskToUpdate(version.ToString(), updates.Version)) return;
            icon.ShowBalloonTip(5000, "Herrick.AI", $"Downloading {version}. Herrick.AI restarts when it's done.",
                ToolTipIcon.Info);
            await manager.DownloadUpdatesAsync(found,
                percent => ui.Post(_ => update.Text = $"Downloading… {percent}%", null));
            update.Text = $"Updating to {version}…";
            // Installs once this app exits, then starts the new version. Exit straight after: the installer waits
            // only a minute.
            manager.WaitExitThenApplyUpdates(found.TargetFullRelease, silent: true, restart: true);
            ExitThread();
        }
        catch (Exception e)
        {
            icon.ShowBalloonTip(5000, "Herrick.AI", "Herrick.AI could not update: " + e.Message, ToolTipIcon.Warning);
        }
        finally
        {
            update.Text = "Check for updates";
            update.Enabled = true;
        }
    }

    // The Windows dialog that offers a new version: Yes downloads and installs it.
    static bool AskToUpdate(string available, string? running) =>
        TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = "Herrick.AI",
            Heading = $"Herrick.AI {available} is available",
            Text = $"You have {running}. Download and install it now? Herrick.AI restarts to finish.",
            Icon = TaskDialogIcon.Information,
            Buttons = { TaskDialogButton.Yes, TaskDialogButton.Cancel },
        }) == TaskDialogButton.Yes;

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

    // The icon's tip: the version, then which connections in the Desktop's own ai.json, the default config that apps
    // sending no settings use, can answer now, and why the others can't. Windows shows at most 127 characters, so a long
    // list is shortened.
    static string Summary(string name, string? error, IReadOnlyList<Availability> latest)
    {
        var title = name + " · default config";
        if (error != null) return title + "\nThe allowance check failed";
        if (latest.Count == 0) return title + "\nNothing is set up in ai.json";
        var ready = latest.Where(a => a.IsAvailable).Select(a => a.Route.Id).ToList();
        var notReady = latest.Where(a => !a.IsAvailable).ToList();
        string Tip(bool reasons) => $"{title}\nReady: {(ready.Count > 0 ? string.Join(", ", ready) : "none")}" +
            (notReady.Count == 0 ? "" : "\nNot ready: " +
                string.Join(", ", notReady.Select(a => reasons ? $"{a.Route.Id} ({a.Status})" : a.Route.Id)));
        return new[] { Tip(reasons: true), Tip(reasons: false), $"{title}\n{ready.Count} of {latest.Count} ready" }
            .First(tip => tip.Length <= 127);
    }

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
