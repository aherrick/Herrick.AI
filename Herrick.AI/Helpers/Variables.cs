using System.Text.RegularExpressions;

namespace Herrick.AI;

/// <summary>
/// Fills in each ${NAME} in a setting from the environment variable of that name, so keys can stay out of ai.json.
/// A variable set with setx is found without restarting the app.
/// </summary>
internal static partial class Variables
{
    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex Pattern();

    /// <summary>The value with each ${NAME} replaced, by nothing when that variable isn't set. Null stays null.</summary>
    public static string? Expand(string? value) => value == null ? null : Pattern().Replace(value, match =>
    {
        var name = match.Groups[1].Value;
        return (Environment.GetEnvironmentVariable(name) ?? (OperatingSystem.IsWindows()
            ? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) : null))?.Trim() ?? "";
    });

    /// <summary>The variables a value names.</summary>
    public static IEnumerable<string> Names(string? value) =>
        value == null ? [] : Pattern().Matches(value).Select(match => match.Groups[1].Value);
}
