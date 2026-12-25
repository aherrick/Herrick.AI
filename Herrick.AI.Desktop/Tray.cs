using System.ComponentModel;
using System.Diagnostics;
using Herrick.AI.Desktop.Services;
using Microsoft.Win32;

namespace Herrick.AI.Desktop;

/// <summary>
/// The tray icon. Click it for the dashboard; right-click for the version, to start with Windows, update or exit. It also
/// says when a coding session needs you, and when two Claude accounts have the same login.
/// </summary>
sealed class Tray : ApplicationContext
{
    readonly NotifyIcon icon;

    public Tray(DesktopOptions options, Updates updates)
    {
        var menu = new ContextMenuStrip();
        // Creating the first control installs the UI thread's context. An update's progress is posted to it.
        var ui = SynchronizationContext.Current!;
        // The version running, which opens the project on GitHub. A copy run from a build has none.
        var name = updates.Version is { } running ? $"Herrick.AI v{running}" : "Herrick.AI (build)";
        menu.Items.Add(name, null, (_, _) => Shell.Open(Updates.Repository));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open dashboard", null, (_, _) => Shell.Open(options.Url));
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
        icon = new NotifyIcon { Icon = AppIcon(), Text = name, ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Shell.Open(options.Url); };
        icon.BalloonTipClicked += (_, _) => Shell.Open(options.Url + "#sessions");
        _ = WatchSessions();
    }

    // Says which sessions have come to need you since the last check: one waits for you, or a limit or an error stopped it.
    // It gives you half a minute first, as you may be right there.
    async Task WatchSessions()
    {
        IReadOnlyList<Session>? known = null;
        string? shared = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                var sessions = await Task.Run(() => Sessions.Since(DateTimeOffset.UtcNow.AddDays(-1)).Sessions);
                List<Session> needing = [.. sessions.Where(s => s.Status is "waiting" or "limit" or "error" &&
                    DateTimeOffset.UtcNow - s.LastActive > timer.Period)];
                // What needed you before the app started isn't news.
                Tell([.. needing.ExceptBy((known ?? needing).Select(s => (s.Id, s.LastActive)), s => (s.Id, s.LastActive))]);
                known = needing;
                // Signing in takes whichever login the browser has, so it's easily the same one twice. Even one from before the
                // app started is news, as it halves what you have.
                var sharing = ClaudeAccount.All().FirstOrDefault(account => account.SameAs != null);
                if (sharing?.Name is { } name && name != shared)
                {
                    icon.ShowBalloonTip(5000, $"Claude accounts {sharing.SameAs} and {name} have the same login",
                        $"Both are {sharing.Login?.Email}, so they share one allowance. Sign in to {name} with your other login.",
                        ToolTipIcon.Warning);
                }
                shared = sharing?.Name;
            }
            // The files are other programs', which can be writing to them. The next check comes soon.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        while (await timer.WaitForNextTickAsync());
    }

    // In one notification, as Windows shows only the last of several.
    void Tell(IReadOnlyList<Session> news)
    {
        if (news is [var one])
        {
            // The last thing in a session that a limit or an error stopped is the notice that says so.
            var notice = one.Status == "waiting" ? "" : "\n" + one.Answer;
            icon.ShowBalloonTip(5000, Need(one), (one.Title ?? "Untitled") + notice, ToolTipIcon.None);
        }
        else if (news.Count > 1)
        {
            icon.ShowBalloonTip(5000, $"{news.Count} sessions need you", string.Join('\n', news.Select(Need)), ToolTipIcon.None);
        }

        static string Need(Session session) => new DirectoryInfo(session.Folder).Name + session.Status switch
        {
            "waiting" => " is waiting for you",
            "limit" => " stopped at the plan's limit",
            _ => " was stopped by an error"
        };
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
