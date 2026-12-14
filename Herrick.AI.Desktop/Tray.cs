using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text.Json;
using Herrick.AI.Desktop.Services;
using Microsoft.Win32;

namespace Herrick.AI.Desktop;

/// <summary>
/// The tray icon. Click it for the dashboard; right-click to check allowances, edit settings, start with Windows or exit.
/// </summary>
sealed class Tray : ApplicationContext
{
    readonly NotifyIcon icon;

    public Tray(DesktopOptions options, Gateway gateway, Poller poller)
    {
        var menu = new ContextMenuStrip();
        // Creating the first control installs the UI thread's context. Updates from the poller are posted to it.
        var ui = SynchronizationContext.Current!;
        icon = new NotifyIcon { Icon = Glyph(), Text = "Herrick.AI", ContextMenuStrip = menu, Visible = true };
        menu.Items.Add("Open dashboard", null, (_, _) => Shell.Open(options.Url));
        menu.Items.Add("Check allowances now", null, async (_, _) => await poller.CheckAsync(CancellationToken.None));
        menu.Items.Add("Edit settings", null, (_, _) => Shell.Open(gateway.SettingsPath));
        menu.Items.Add("Reload settings", null, (_, _) => Reload(gateway, poller));
        menu.Items.Add("Open data folder", null, (_, _) => Shell.Open(options.Folder));
        menu.Items.Add(new ToolStripSeparator());
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = StartWithWindows.IsOn };
        startup.Click += (_, _) => Toggle(startup);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Shell.Open(options.Url); };
        poller.Checked += () => ui.Post(_ => icon.Text = Summary(poller), null);
    }

    void Reload(Gateway gateway, Poller poller)
    {
        try
        {
            gateway.Reload();
            icon.ShowBalloonTip(3000, "Herrick.AI", "Settings reloaded.", ToolTipIcon.Info);
            _ = poller.CheckAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            icon.ShowBalloonTip(5000, "Herrick.AI", "ai.json was not applied: " + e.Message, ToolTipIcon.Error);
        }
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

    // Drawn at startup, so the app ships no image files.
    static Icon Glyph()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var fill = new SolidBrush(Color.FromArgb(0x25, 0x7d, 0xe0));
            graphics.FillEllipse(fill, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
            using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            graphics.DrawString("AI", font, Brushes.White, new RectangleF(0, 1, 32, 32), center);
        }
        return Icon.FromHandle(bitmap.GetHicon());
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
