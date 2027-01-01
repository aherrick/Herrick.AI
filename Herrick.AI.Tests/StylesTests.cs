using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Herrick.AI.Tests;

/// <summary>How the Desktop's dashboard looks, which it shares with Herrick.Dev's.</summary>
public sealed class StylesTests
{
    // Only a PC with the code of both apps, in folders next to each other, can compare them.
    [Fact]
    public void Shared_styles_are_the_same_in_Herrick_Dev()
    {
        var repository = Path.GetFullPath("../..", ThisFile());
        var theirs = Path.Combine(repository, "../Herrick.Dev/Herrick.Dev/wwwroot/herrick.css");
        Assert.SkipUnless(File.Exists(theirs), "Herrick.Dev's code isn't in the folder next to this one's.");
        Assert.Equal(File.ReadAllText(theirs),
            File.ReadAllText(Path.Combine(repository, "Herrick.AI.Desktop/Dashboard/herrick.css")), ignoreLineEndingDifferences: true);
    }

    [Fact]
    public void Every_card_has_an_icon()
    {
        var page = File.ReadAllText(Path.GetFullPath("../../Herrick.AI.Desktop/Dashboard/index.html", ThisFile()));
        // The script draws some cards, and gives heading() the name of the icon.
        Assert.DoesNotMatch("<h2(?!><svg )|'h2', {}, (?!drawn)", page);
        Assert.Equal(Names("<symbol id=\"icon-(\\w+)\""),
            Names("<use href=\"#icon-(\\w+)\"|(?:heading\\(|sessionCard\\(|show\\('\\w+', )'(\\w+)', '"));

        IEnumerable<string> Names(string pattern) => Regex.Matches(page, pattern)
            .Select(match => match.Groups.Values.Skip(1).Single(group => group.Success).Value).Distinct().Order();
    }

    [Fact]
    public void Every_card_folds()
    {
        var page = File.ReadAllText(Path.GetFullPath("../../Herrick.AI.Desktop/Dashboard/index.html", ThisFile()));
        // Each has a name of its own to be remembered by, and the script says what's on it when it's closed.
        var names = Regex.Matches(page, "<section class=\"card\"(?: data-card=\"(\\w+)\")?>").Select(card => card.Groups[1].Value).ToList();
        Assert.Equal(names.Distinct(), names);
        Assert.All(names, name => Assert.Contains($"overview('{name}', ", page));
    }

    static string ThisFile([CallerFilePath] string path = "") => path;
}
