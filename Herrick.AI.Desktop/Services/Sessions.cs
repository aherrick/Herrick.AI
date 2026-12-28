using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Herrick.AI.Desktop.Services;

/// <summary>A conversation with a coding agent on this PC.</summary>
/// <param name="Conversation">The same in every copy of it that another tool made in another account.</param>
/// <param name="Tool">"Claude", "Codex" or "Copilot".</param>
/// <param name="Account">The Claude account it belongs to, or null for Codex and Copilot.</param>
/// <param name="Folder">The folder it was started in, which is where to go back to it.</param>
/// <param name="WorkingIn">The folder it last worked in, when that is another one.</param>
/// <param name="Status">
/// "working"; "waiting" for you partway, such as for a permission; "idle", when it replied and is still open; "replied",
/// when it's closed; "cut off" partway through a reply; "limit" when its plan ran out; "stopped" by you; or "error".
/// </param>
/// <param name="IsOpen">
/// Whether it's open now. Codex doesn't record that, so its sessions never are, and Copilot's only while they're at work or
/// wait for you.
/// </param>
/// <param name="Asked">The start of your last prompt.</param>
/// <param name="Answer">The end of its last reply, which is where it says what comes next.</param>
/// <param name="LimitedUntil">When the limit that stopped it is over, if one did.</param>
/// <param name="Agents">How many agents it has at work. Only looked up for Claude.</param>
sealed record Session(string Id, [property: JsonIgnore] string Conversation, string Tool, string? Account, string Folder,
    string? WorkingIn, string? Title, string? Model, DateTimeOffset LastActive, string Status, bool IsOpen,
    string? Asked, string? Answer, DateTimeOffset? LimitedUntil = null, int Agents = 0);

/// <summary>
/// The sessions of Claude Code, Codex and Copilot, read from the transcripts they keep on this PC. They write as they
/// go, so what a power cut interrupted is here too. The formats are their own and can change with an update, so a
/// transcript that can't be read is counted instead of passed over in silence. Nothing here is ever written to.
/// </summary>
static partial class Sessions
{
    // Codex doesn't say which sessions are open. One that wrote this recently is taken to be still at work.
    static readonly TimeSpan CodexQuiet = TimeSpan.FromMinutes(10);

    static readonly string User = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>When Windows started. A session that was open before that was closed by it, such as by a power cut.</summary>
    public static DateTimeOffset RestartedAt => DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64);

    /// <summary>
    /// The sessions active since a time, those still open that have been idle for up to a week longer, and those with the
    /// given ids however old they are, latest first. Also how many transcripts couldn't be read.
    /// </summary>
    public static (IReadOnlyList<Session> Sessions, int Unreadable) Since(DateTimeOffset since,
        params IReadOnlyCollection<string> ids)
    {
        var found = new List<Session>();
        var unreadable = 0;
        foreach (var account in ClaudeAccount.All())
        {
            var open = OpenInClaude(account);
            Read(Path.Combine(account.Folder, "projects"), "*.jsonl", 1, path => Claude(path, account, open));
        }
        var titles = CodexTitles();
        Read(Path.Combine(User, ".codex", "sessions"), "rollout-*.jsonl", 3, path => Codex(path, titles));
        Read(Path.Combine(User, ".copilot", "session-state"), "events.jsonl", 1, Copilot);

        // The Multi-Account Switcher extension copies a conversation to go on with it in another account, so only the account
        // with the newest copy has all of it.
        var current = found.GroupBy(session => session.Conversation).SelectMany(copies =>
        {
            var account = copies.MaxBy(copy => copy.LastActive)?.Account;
            return copies.Where(copy => copy.Account == account);
        });
        return ([.. current.OrderByDescending(session => session.LastActive)], unreadable);

        void Read(string folder, string pattern, int depth, Func<string, Session?> read)
        {
            foreach (var path in Transcripts(folder, pattern, depth, since, ids))
            {
                try
                {
                    if (read(path) is { } session &&
                        (session.LastActive >= since || session.IsOpen || ids.Contains(session.Id)))
                    {
                        found.Add(session);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                    or FormatException)
                {
                    unreadable++;
                }
            }
        }
    }

    // Windows can leave a file's date as it was while a program keeps the file open, so files dated up to a week
    // earlier are read too. Each tool has a session's id in the path of its transcript.
    static IEnumerable<string> Transcripts(string folder, string pattern, int depth, DateTimeOffset since,
        IReadOnlyCollection<string> ids) =>
        !Directory.Exists(folder) ? [] : new DirectoryInfo(folder)
            .EnumerateFiles(pattern, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = depth })
            .Where(file => file.LastWriteTimeUtc >= since.UtcDateTime.AddDays(-7) || ids.Any(file.FullName.Contains))
            .Select(file => file.FullName);

    static Session? Claude(string path, ClaudeAccount account, Dictionary<string, JsonNode> open)
    {
        // Claude can move to other folders later, but it's listed under the one it started in.
        if (Lines(path).FirstOrDefault(line => line["cwd"] != null) is not { } first)
        {
            return null;
        }
        var id = Path.GetFileNameWithoutExtension(path);
        var folder = (string?)first["cwd"] ?? "";
        return FromEnd(path, lines =>
        {
            JsonNode? last = null;
            string? title = null, asked = null, answer = null, model = null;
            foreach (var line in lines)
            {
                switch ((string?)line["type"])
                {
                    case "ai-title":
                        title ??= (string?)line["aiTitle"];
                        break;
                    case "last-prompt":
                        asked ??= (string?)line["lastPrompt"];
                        break;
                    case "user" when IsMessage(line):
                        last ??= line;
                        break;
                    case "assistant" when IsMessage(line):
                        last ??= line;
                        answer ??= Text(line["message"]?["content"]);
                        // Claude Code writes its own notices, such as a limit reached, as answers from this model.
                        model ??= (string?)line["message"]?["model"] is { } name and not "<synthetic>" ? name : null;
                        break;
                }
                if (title != null && asked != null && answer != null && model != null)
                {
                    break;
                }
            }
            if (last?["timestamp"] is not { } time)
            {
                return null;
            }
            var process = open.GetValueOrDefault(id);
            var status = Status(ClaudeTurn(last), process != null, (string?)process?["status"]);
            // While its agents work, the session itself can write nothing for hours, not even when one of them asks you
            // something.
            var agents = status == "working" ? AgentsAtWork(path, Time(process?["startedAt"])) : [];
            var latest = status == "waiting" ? [Time(process?["statusUpdatedAt"])] : agents;
            return new Session(id, (string?)first["uuid"] ?? id, "Claude", account.Name, folder,
                (string?)last["cwd"] is { } now && !IsSameFolder(now, folder) ? now : null, title ?? Start(asked, 100), model,
                latest.Append((DateTimeOffset)time).Max(), status, process != null, Start(asked), End(answer),
                (double?)last["quotaLimits"]?["resetsAt"] is { } reset ? DateTimeOffset.UnixEpoch.AddSeconds(reset) : null,
                agents.Count);
        });
    }

    // Neither a subagent's message nor what Claude Code adds by itself, such as a slash command it ran or a note that a
    // background task ended.
    static bool IsMessage(JsonNode line) => (bool?)line["isSidechain"] != true && (bool?)line["isMeta"] != true &&
        Text(line["message"]?["content"]) is var text &&
        text?.StartsWith("<command-name>", StringComparison.Ordinal) != true &&
        text?.StartsWith("<local-command", StringComparison.Ordinal) != true &&
        text?.StartsWith("<task-notification>", StringComparison.Ordinal) != true;

    static string ClaudeTurn(JsonNode last)
    {
        if ((string?)last["type"] == "user")
        {
            return Text(last["message"]?["content"])?.StartsWith("[Request interrupted by user", StringComparison.Ordinal) == true
                ? "stopped" : "unfinished";
        }
        if ((string?)last["apiError"] is { } error)
        {
            return error == "usage_limit_reached" ? "limit" : "error";
        }
        return (string?)last["message"]?["stop_reason"] is null or "tool_use" ? "unfinished" : "replied";
    }

    // When each agent that a session has at work last wrote something. Claude Code marks one that has finished in the file
    // beside its transcript, but not one that was stopped, nor one that was cut off before the session was opened again.
    static List<DateTimeOffset> AgentsAtWork(string path, DateTimeOffset opened)
    {
        var atWork = new List<DateTimeOffset>();
        var folder = Path.Combine(Path.ChangeExtension(path, null), "subagents");
        foreach (var file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.jsonl") : [])
        {
            if ((bool?)ReadJson(Path.ChangeExtension(file, "meta.json"))?["finished"] != true &&
                FromEnd(file, lines => lines.FirstOrDefault(line => (string?)line["type"] is "user" or "assistant")) is { } last &&
                ClaudeTurn(last) == "unfinished" && (DateTimeOffset?)last["timestamp"] is { } time && time > opened)
            {
                atWork.Add(time);
            }
        }
        return atWork;
    }

    // The sessions an account has open, each with the file in which its Claude Code process keeps what it's doing.
    static Dictionary<string, JsonNode> OpenInClaude(ClaudeAccount account)
    {
        var open = new Dictionary<string, JsonNode>();
        var folder = Path.Combine(account.Folder, "sessions");
        foreach (var file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.json") : [])
        {
            if (ReadJson(file) is { } process && (string?)process["sessionId"] is { } id &&
                (int?)process["pid"] is { } pid && IsHeld(file, pid))
            {
                open[id] = process;
            }
        }
        return open;
    }

    static DateTimeOffset Time(JsonNode? milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds((long?)milliseconds ?? 0);

    static Session? Codex(string path, Dictionary<string, string> titles)
    {
        var start = Lines(path).FirstOrDefault()?["payload"];
        // A subagent has a transcript of its own, whose source is the session that started it.
        if ((string?)start?["id"] is not { } id || (string?)start["cwd"] is not { } folder || start["source"] is JsonObject)
        {
            return null;
        }
        return FromEnd(path, lines =>
        {
            DateTimeOffset? at = null;
            string? turn = null, asked = null, answer = null, model = null;
            foreach (var line in lines)
            {
                at ??= (DateTimeOffset?)line["timestamp"];
                var payload = line["payload"];
                switch ((string?)line["type"], (string?)payload?["type"], (string?)payload?["role"])
                {
                    case ("event_msg", "task_complete", _):
                        turn ??= "replied";
                        answer ??= (string?)payload?["last_agent_message"];
                        break;
                    case ("event_msg", "turn_aborted", _):
                        turn ??= "stopped";
                        break;
                    case ("event_msg", "task_started", _):
                        turn ??= "unfinished";
                        break;
                    // Codex adds messages of its own as yours, such as <environment_context>.
                    case ("response_item", "message", "user") when Text(payload?["content"]) is { } text &&
                        !text.StartsWith('<'):
                        asked ??= text;
                        break;
                    case ("turn_context", _, _):
                        model ??= (string?)payload?["model"];
                        break;
                }
                if (turn != null && asked != null && answer != null && model != null)
                {
                    break;
                }
            }
            if (at is not { } time || turn == null)
            {
                return null;
            }
            var busy = turn == "unfinished" && time > RestartedAt && DateTimeOffset.UtcNow - time < CodexQuiet;
            return new Session(id, id, "Codex", null, folder, null, titles.GetValueOrDefault(id) ?? Start(asked, 100), model,
                time, Status(turn, false, busy ? "busy" : null), false, Start(asked), End(answer));
        });
    }

    static Dictionary<string, string> CodexTitles()
    {
        var titles = new Dictionary<string, string>();
        var index = Path.Combine(User, ".codex", "session_index.jsonl");
        foreach (var line in File.Exists(index) ? Lines(index) : [])
        {
            if ((string?)line["id"] is { } id && (string?)line["thread_name"] is { } title)
            {
                titles[id] = title;
            }
        }
        return titles;
    }

    static Session? Copilot(string path)
    {
        // A program's prompt through Copilot's SDK leaves a session too, but not one of yours to go back to.
        using var workspace = new StreamReader(Open(Path.Combine(Path.GetDirectoryName(path) ?? "", "workspace.yaml")));
        if (workspace.ReadToEnd().Contains("\nlast_client_name: sdk"))
        {
            return null;
        }
        string? id = null, folder = null, title = null;
        foreach (var line in Lines(path))
        {
            var data = line["data"];
            id ??= (string?)data?["sessionId"];
            folder ??= (string?)data?["context"]?["cwd"];
            if ((string?)line["type"] == "user.message")
            {
                title = (string?)data?["content"];
                break;
            }
        }
        // VS Code starts a session with each new chat, whether or not anything is asked in it.
        if (id == null || folder == null || title == null)
        {
            return null;
        }
        // The lock is named after the process that has the session: inuse.1234.lock. VS Code has one for all its windows, which
        // keeps a session after the reply too, whether or not its chat is still open. So that alone doesn't make it open.
        var isHeld = Directory.EnumerateFiles(Path.GetDirectoryName(path) ?? "", "inuse.*.lock").Any(file =>
            int.TryParse(Path.GetFileName(file).Split('.')[1], out var pid) && IsHeld(file, pid));
        return FromEnd(path, lines =>
        {
            DateTimeOffset? at = null;
            bool? waits = null;
            string? turn = null, asked = null, answer = null, model = null;
            foreach (var line in lines)
            {
                var type = (string?)line["type"] ?? "";
                // In autopilot mode, this ends its reply instead of a message.
                if (type == "session.task_complete")
                {
                    turn ??= "replied";
                }
                // Closing VS Code writes to every session it had open, which isn't work on them.
                if (type.StartsWith("session.", StringComparison.Ordinal))
                {
                    continue;
                }
                at ??= (DateTimeOffset?)line["timestamp"];
                var data = line["data"];
                // While it waits for you to allow something or to answer, it writes nothing more but hooks.
                if (!type.StartsWith("hook.", StringComparison.Ordinal))
                {
                    waits ??= type == "permission.requested" ||
                        (type == "tool.execution_start" && (string?)data?["toolName"] == "ask_user");
                }
                switch (type)
                {
                    case "abort":
                        turn ??= "stopped";
                        break;
                    case "user.message":
                        turn ??= "unfinished";
                        // In that mode it also tells itself to go on, as if you had.
                        asked ??= (bool?)data?["isAutopilotContinuation"] == true ? null : (string?)data?["content"];
                        break;
                    case "assistant.message":
                        // A message that asks for tools goes on once they have run.
                        turn ??= data?["toolRequests"] is JsonArray { Count: > 0 } ? "unfinished" : "replied";
                        answer ??= Text(data?["content"]);
                        model ??= (string?)data?["model"];
                        break;
                }
                if (turn != null && asked != null && answer != null && model != null)
                {
                    break;
                }
            }
            var doing = !isHeld || turn != "unfinished" ? null : waits == true ? "waiting" : "busy";
            var isOpen = doing != null;
            return at is not { } time || turn == null ? null : new Session(id, id, "Copilot", null, folder, null,
                Start(title, 100), model, time, Status(turn, isOpen, doing), isOpen, Start(asked), End(answer));
        });
    }

    // What it's doing is "busy", "waiting" for you, or neither, such as when it was cut off and has only been opened again.
    static string Status(string turn, bool isOpen, string? doing) => (turn, doing) switch
    {
        (_, "busy") => "working",
        // It can have replied already, when it's one of its agents that asks.
        ("unfinished" or "replied", "waiting") => "waiting",
        ("unfinished", _) => "cut off",
        ("replied", _) when isOpen => "idle",
        _ => turn
    };

    /// <summary>
    /// Whether the process that wrote a lock file is still running. A power cut leaves lock files behind, and Windows
    /// gives their process ids to other programs, so one that started after the file was written isn't the one.
    /// </summary>
    public static bool IsHeld(string path, int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime <= File.GetLastWriteTime(path);
        }
        // It's gone, or it's a system process, which none of these tools is.
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public static bool IsSameFolder(string? one, string? other) => string.Equals(
        Path.TrimEndingDirectorySeparator(one ?? ""), Path.TrimEndingDirectorySeparator(other ?? ""),
        StringComparison.OrdinalIgnoreCase);

    /// <summary>A small JSON file, or null when it's gone, being written, or damaged by a power cut.</summary>
    public static JsonNode? ReadJson(string path)
    {
        try
        {
            using var reader = new StreamReader(Open(path));
            return Parse(reader.ReadToEnd());
        }
        catch (IOException)
        {
            return null;
        }
    }

    // What `read` makes of a transcript's last lines, newest first. Some transcripts are gigabytes, so only the end is
    // read, and more of it only when that wasn't enough.
    static T? FromEnd<T>(string path, Func<IEnumerable<JsonNode>, T?> read) where T : class
    {
        using var file = Open(path);
        for (var size = 1 << 20; ; size *= 8)
        {
            var end = new byte[Math.Min(size, file.Length)];
            file.Seek(-end.Length, SeekOrigin.End);
            file.ReadExactly(end);
            var found = read(Encoding.UTF8.GetString(end).Split('\n').Reverse().Select(Parse).OfType<JsonNode>());
            if (found != null || end.Length < size || size >= 1 << 26)
            {
                return found;
            }
        }
    }

    static IEnumerable<JsonNode> Lines(string path)
    {
        using var reader = new StreamReader(Open(path));
        while (reader.ReadLine() is { } line)
        {
            if (Parse(line) is { } json)
            {
                yield return json;
            }
        }
    }

    // The tool may be writing to the file right now.
    static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>Null for a line that is still being written, or that a power cut damaged.</summary>
    public static JsonNode? Parse(string line)
    {
        try
        {
            return string.IsNullOrWhiteSpace(line) ? null : JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A message's text, without its images, thinking and tool calls. Null when it has none.
    static string? Text(JsonNode? content)
    {
        var text = content is JsonArray blocks
            ? string.Join(' ', blocks.Select(block => (string?)block?["text"]).OfType<string>())
            : (string?)content;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    static string? Start(string? text, int length = 300) =>
        Words(text) is { } words && words.Length > length ? words[..length] + "…" : Words(text);
    static string? End(string? text) => Words(text) is { Length: > 500 } words ? "…" + words[^500..] : Words(text);

    static string? Words(string? text) => text == null ? null : string.Join(' ',
        Markdown().Replace(text, "$1").Split(default(char[]), StringSplitOptions.RemoveEmptyEntries));

    // What Markdown adds to the words: a link's address, bold, code, headings and bullets.
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)|\*\*|`|^\s*(?:#+|[-*]) ", RegexOptions.Multiline)]
    private static partial Regex Markdown();
}
