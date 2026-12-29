using System.Diagnostics;
using System.IO.Compression;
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
    // Herrick.AI's own extension, in the VsCode folder of its repository. It chooses the Claude account a window uses.
    const string Extension = "aherrick.herrick-ai";

    static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// <summary>
    /// Goes back to a session, or goes on with one of Claude's on another account, which it then moves to. Returns why it
    /// couldn't, or null when it did.
    /// </summary>
    public static async Task<string?> Open(Session session, string? account = null)
    {
        if (!Directory.Exists(session.Folder))
        {
            return $"{session.Folder} isn't there any more.";
        }
        if (Installed() is not (var scheme, var exe, var user))
        {
            return "VS Code isn't installed.";
        }
        Run(exe, session.Folder);
        // VS Code gives a link to the window that was last in front, and a new window goes back to the tab it last showed,
        // so the folder's window has to be up first.
        if (!await Until(() => HasWindow(session.Folder), seconds: 30))
        {
            return $"VS Code is still opening {session.Folder}. Try again once it's up.";
        }
        if (session.Tool == "Copilot")
        {
            if (CopilotChat(user, session.Id) is not { } chat)
            {
                return "VS Code doesn't have this Copilot chat, so only its folder was opened.";
            }
            // This link finds the folder's window by itself. Should that be gone by now, _blank makes VS Code open a new one
            // rather than replace the folder in another window.
            Follow($"file/{new Uri(session.Folder).AbsolutePath}?windowId=_blank&session={Uri.EscapeDataString(chat)}");
            return null;
        }
        if (session.Tool == "Codex")
        {
            Follow($"openai.chatgpt/local/{session.Id}");
            return null;
        }
        if (session.Account is not { } from || ClaudeAccount.All().Count == 1)
        {
            Follow($"anthropic.claude-code/open?session={session.Id}");
            return null;
        }
        if (!await Install(scheme, exe))
        {
            return "VS Code didn't take Herrick.AI's extension, which opens a session on its Claude account.";
        }
        Follow($"{Extension}/open?session={session.Id}&from={Uri.EscapeDataString(from)}" +
            $"&account={Uri.EscapeDataString(account ?? from)}");
        return null;

        void Follow(string link) => Run(exe, "--open-url", "--", $"{scheme}://{link}");
    }

    // The scheme of VS Code's links, its exe, and its user folder, where it keeps its state.
    static (string Scheme, string Exe, string User)? Installed()
    {
        foreach (var (scheme, folder) in new[] { ("vscode-insiders", "Code - Insiders"), ("vscode", "Code") })
        {
            // What Windows runs for a link: "C:\...\Code.exe" --open-url -- "%1"
            if (Registry.GetValue($@"HKEY_CLASSES_ROOT\{scheme}\shell\open\command", "", null) is string command)
            {
                return (scheme, command.Split('"')[1], Path.Combine(AppData, folder, "User"));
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

    // Installs Herrick.AI's extension, unless this version is there already, or a newer one, which VS Code would keep. VS Code
    // takes one as a zip, with its files in a folder named extension.
    static async Task<bool> Install(string scheme, string exe)
    {
        using var manifest = Open("package.json");
        var version = Version.Parse($"{JsonNode.Parse(manifest)?["version"]}");
        var extensions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $".{scheme}", "extensions");
        if (IsInstalled())
        {
            return true;
        }
        var package = Path.Combine(Path.GetTempPath(), "herrick-ai.vsix");
        using (var zip = new ZipArchive(File.Create(package), ZipArchiveMode.Create))
        {
            foreach (var name in (string[])["package.json", "extension.js"])
            {
                using var file = Open(name);
                using var entry = zip.CreateEntry("extension/" + name).Open();
                file.CopyTo(entry);
            }
        }
        // code.cmd, or code-insiders.cmd.
        var cli = Path.Combine(Path.GetDirectoryName(exe) ?? "", "bin", scheme.Replace("vscode", "code") + ".cmd");
        using var process = Process.Start(new ProcessStartInfo(cli, ["--install-extension", package]) { CreateNoWindow = true });
        if (!await Until(IsInstalled, seconds: 30))
        {
            return false;
        }
        // The windows that are open start to use it a moment later.
        await Task.Delay(3000);
        return true;

        // Each version has a folder of its own there.
        bool IsInstalled() => Directory.Exists(extensions) && Directory.EnumerateDirectories(extensions, $"{Extension}-*")
            .Any(folder => Version.TryParse(Path.GetFileName(folder)[$"{Extension}-".Length..], out var found) && found >= version);

        static Stream Open(string name) => typeof(VsCode).Assembly.GetManifestResourceStream("VsCode/" + name)
            ?? throw new InvalidOperationException("The VS Code extension is missing from the build.");
    }

    // VS Code gives each Copilot chat an id of its own, and keeps the one that Copilot's transcript has along with it.
    static string? CopilotChat(string user, string id)
    {
        try
        {
            return Query(Path.Combine(user, "globalStorage", "agent-host.db"), """
                SELECT 'agent-host-' || owner_session_uri FROM chats_v2
                WHERE json_extract(provider_data, '$.sdkSessionId') = $value AND tombstoned = 0
                """, id);
        }
        // This VS Code doesn't have the file, or keeps something else in it.
        catch (SqliteException)
        {
            return null;
        }
    }

    // The first value that a query finds in one of VS Code's databases. Not pooled, so that the file is let go at once.
    static string? Query(string path, string sql, string value)
    {
        using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$value", value);
        using var row = command.ExecuteReader();
        return row.Read() ? row.GetString(0) : null;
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
