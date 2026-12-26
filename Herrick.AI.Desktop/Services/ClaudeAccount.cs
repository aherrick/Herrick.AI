using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// A Claude account on this PC: the usual one, or one that Claude Code keeps in a folder of its own, whose name it goes by.
/// </summary>
/// <param name="Name">"default" for the usual account.</param>
/// <param name="Home">The folder CLAUDE_CONFIG_DIR names for the account, or null for the usual one.</param>
sealed record ClaudeAccount(string Name, string? Home)
{
    public const string Default = "default";

    static readonly string User = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Where Claude Code keeps the account's transcripts and locks.</summary>
    public string Folder => Home ?? Path.Combine(User, ".claude");

    /// <summary>Who is signed in to it, or null when nobody is.</summary>
    public ClaudeLogin? Login => Sessions.ReadJson(Path.Combine(Home ?? User, ".claude.json"))?["oauthAccount"] is { } login
        ? new($"{login["accountUuid"]} {login["organizationUuid"]}", (string?)login["emailAddress"],
            PlanName(login), (DateTimeOffset?)login["subscriptionCreatedAt"])
        : null;

    // Claude Code doesn't have the name for every account, but it does have the kind of plan.
    static string? PlanName(JsonNode login) => (string?)login["planDisplayName"] ??
        ((string?)login["organizationType"], (string?)login["organizationRateLimitTier"]) switch
        {
            ("claude_max", "default_claude_max_20x") => "Ultra",
            ("claude_max", _) => "Max",
            ("claude_pro", _) => "Pro",
            _ => null
        };

    /// <summary>The first other account with the same login, if this isn't the first. They share one allowance.</summary>
    public string? SameAs => Login is { } login
        ? All().TakeWhile(other => other != this).FirstOrDefault(other => other.Login?.Id == login.Id)?.Name
        : null;

    /// <summary>
    /// The usual account, then the others you signed in to with CLAUDE_CONFIG_DIR set, where people keep them:
    /// .claude-work in your user folder, as in Claude Code's docs, or .claude-accounts\work, as in Herrick.AI's.
    /// </summary>
    public static IReadOnlyList<ClaudeAccount> All()
    {
        var accounts = new DirectoryInfo(Path.Combine(User, ".claude-accounts"));
        return
        [
            new(Default, null),
            .. new DirectoryInfo(User).EnumerateDirectories(".claude-*")
                .Concat(accounts.Exists ? accounts.EnumerateDirectories() : [])
                .Where(folder => File.Exists(Path.Combine(folder.FullName, ".claude.json")))
                .Select(folder => new ClaudeAccount(folder.Name.TrimStart('.'), folder.FullName))
        ];
    }
}

/// <summary>Who a Claude account is signed in as.</summary>
/// <param name="Id">The person and the organization, as someone can be in several, each with an allowance of its own.</param>
/// <param name="Plan">Such as "Max" or "Ultra".</param>
/// <param name="PlanBegan">It renews each month on the same day.</param>
sealed record ClaudeLogin([property: JsonIgnore] string Id, string? Email, string? Plan, DateTimeOffset? PlanBegan);
