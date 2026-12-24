namespace Herrick.AI.Desktop.Services;

/// <summary>
/// A Claude account on this PC: the usual one, or one that the Multi-Account Switcher extension for VS Code keeps in a
/// folder of its own, whose name it goes by.
/// </summary>
/// <param name="Name">"default" for the usual account.</param>
/// <param name="Home">The folder CLAUDE_CONFIG_DIR names for the account, or null for the usual one.</param>
sealed record ClaudeAccount(string Name, string? Home)
{
    public const string Default = "default";

    static readonly string User = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Where Claude Code keeps the account's transcripts and locks.</summary>
    public string Folder => Home ?? Path.Combine(User, ".claude");

    public static IReadOnlyList<ClaudeAccount> All()
    {
        var others = new DirectoryInfo(Path.Combine(User, ".claude-accounts"));
        // The switcher's own files are there too, in folders that start with a dot.
        return
        [
            new(Default, null),
            .. others.Exists
                ? others.EnumerateDirectories().Where(folder => !folder.Name.StartsWith('.'))
                    .Select(folder => new ClaudeAccount(folder.Name, folder.FullName))
                : []
        ];
    }
}
