using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// The way back to a session: its folder's VS Code window, on the Claude account the session belongs to, with the session
/// open in it.
/// </summary>
static class VsCode
{
    // The Multi-Account Switcher extension. VS Code keeps the account chosen in a window with that window's own state.
    const string Switcher = "kahuecosta.claude-code-multi-account";
    const string SwitcherDefault = "__default__";

    static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>Goes back to a session. Returns why it couldn't, or null when it did.</summary>
    public static async Task<string?> Open(Session session)
    {
        if (!Directory.Exists(session.Folder))
        {
            return $"{session.Folder} isn't there any more.";
        }
        if (Installed() is not (var scheme, var exe, var windows))
        {
            return "VS Code isn't installed.";
        }
        Run(exe, session.Folder);
        // VS Code has no link to a Copilot session. Copilot's own list in that window is the way from here.
        if (session.Tool == "Copilot")
        {
            return null;
        }
        // VS Code gives a link to the window that was last in front, so the folder's window has to be up first.
        if (!await Until(() => HasWindow(session.Folder), seconds: 30))
        {
            return $"VS Code is still opening {session.Folder}. Try again once it's up.";
        }
        if (session.Tool == "Codex")
        {
            Follow($"openai.chatgpt/local/{session.Id}");
            return null;
        }
        // An open session keeps the account it was opened with, whichever one its window uses by now.
        if (!session.IsOpen && AccountIn(windows, session.Folder) != session.Account)
        {
            // The switcher asks in VS Code before it switches, as any web page could send it this link.
            Follow($"{Switcher}/switch?account=" +
                Uri.EscapeDataString(session.Account is null or ClaudeAccount.Default ? SwitcherDefault : session.Account));
            if (!await Until(() => AccountIn(windows, session.Folder) == session.Account, seconds: 90))
            {
                return $"The session belongs to the Claude account {session.Account}, and its window still uses another, so " +
                    "it wasn't opened. Try again, and choose Continue when VS Code asks to switch.";
            }
            // It saves the choice just before the window starts to use it.
            await Task.Delay(2000);
        }
        Follow($"anthropic.claude-code/open?session={session.Id}");
        return null;

        void Follow(string link) => Run(exe, "--open-url", "--", $"{scheme}://{link}");
    }

    // The scheme of VS Code's links, its exe, and where it keeps the state of its windows.
    static (string Scheme, string Exe, string Windows)? Installed()
    {
        foreach (var (scheme, folder) in new[] { ("vscode-insiders", "Code - Insiders"), ("vscode", "Code") })
        {
            // What Windows runs for a link: "C:\...\Code.exe" --open-url -- "%1"
            if (Registry.GetValue($@"HKEY_CLASSES_ROOT\{scheme}\shell\open\command", "", null) is string command)
            {
                return (scheme, command.Split('"')[1], Path.Combine(AppData, folder, "User", "workspaceStorage"));
            }
        }
        return null;
    }

    // Started while it's running, VS Code passes on what it was asked and exits. That takes seconds on a busy PC, and the
    // next request must not get there first.
    static void Run(string exe, params string[] args)
    {
        var isRunning = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Length > 0;
        using var process = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
        if (isRunning)
        {
            process?.WaitForExit(TimeSpan.FromSeconds(30));
        }
    }

    // Claude Code's extension writes a lock file for each window it runs in, with the window's folders.
    static bool HasWindow(string folder) => ClaudeAccount.All()
        .Select(account => Path.Combine(account.Folder, "ide")).Where(Directory.Exists)
        .SelectMany(ide => Directory.EnumerateFiles(ide, "*.lock"))
        .Any(file => Sessions.ReadJson(file) is { } window && (int?)window["pid"] is { } pid && Sessions.IsHeld(file, pid) &&
            window["workspaceFolders"] is JsonArray folders &&
            folders.Any(open => Sessions.IsSameFolder((string?)open, folder)));

    // The Claude account that a folder's window uses: the one chosen in the switcher, or else the usual one.
    static string AccountIn(string windows, string folder)
    {
        // A folder that was deleted and made again has a state for each time. The current one is in use.
        var state = new DirectoryInfo(windows)
            .EnumerateFiles("state.vscdb", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1 })
            .Where(file => (string?)Sessions.ReadJson(Path.Combine(file.DirectoryName ?? "", "workspace.json"))?["folder"]
                is { } uri && uri.StartsWith("file:///", StringComparison.Ordinal) &&
                Sessions.IsSameFolder(Uri.UnescapeDataString(uri["file:///".Length..]).Replace('/', '\\'), folder))
            .MaxBy(file => file.LastWriteTimeUtc);
        if (state == null)
        {
            return ClaudeAccount.Default;
        }
        // Not pooled, so that the file is let go at once.
        using var db = new SqliteConnection($"Data Source={state.FullName};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM ItemTable WHERE key = $switcher";
        command.Parameters.AddWithValue("$switcher", Switcher);
        using var row = command.ExecuteReader();
        return row.Read() && (string?)Sessions.Parse(row.GetString(0))?["selectedAccount"] is { } chosen &&
            chosen != SwitcherDefault ? chosen : ClaudeAccount.Default;
    }

    static async Task<bool> Until(Func<bool> condition, int seconds)
    {
        for (var timer = Stopwatch.StartNew(); !condition(); await Task.Delay(500))
        {
            if (timer.Elapsed.TotalSeconds > seconds)
            {
                return false;
            }
        }
        return true;
    }
}
