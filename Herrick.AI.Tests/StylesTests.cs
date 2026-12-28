using System.Runtime.CompilerServices;

namespace Herrick.AI.Tests;

/// <summary>The styles that the Desktop's dashboard shares with Herrick.Dev's.</summary>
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

    static string ThisFile([CallerFilePath] string path = "") => path;
}
