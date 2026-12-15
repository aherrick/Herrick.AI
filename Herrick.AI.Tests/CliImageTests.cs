using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Herrick.AI.Tests;

/// <summary>Gemini and Grok read images over ACP: a fresh session each time, and fallback when that fails.</summary>
public class CliImageTests : OfflineTest
{
    const string AcpTest = "HERRICK_AI_ACP_TEST";
    const string AcpTrace = "HERRICK_AI_ACP_TRACE";

    async Task<string[]> Images()
    {
        var png = Path.Combine(Folder, "large.png");
        var jpg = Path.Combine(Folder, "second.jpg");
        await File.WriteAllBytesAsync(png, new byte[40000]);
        await File.WriteAllBytesAsync(jpg, [1, 2, 3]);
        return [png, jpg];
    }

    [Theory]
    [InlineData("gemini")]
    [InlineData("grok")]
    public async Task ImagesGoOverStdinInAFreshSession(string name)
    {
        var images = await Images();
        try
        {
            var trace = Path.Combine(Folder, name + "-acp.txt");
            Environment.SetEnvironmentVariable(AcpTrace, trace);
            var client = new HerrickAI(name == "gemini" ? new Settings { Gemini = Cli() } : new Settings { Grok = Cli() });
            var plain = await client.QueryAsync("Look at these images.", images);
            var typed = await client.QueryAsync<House>("Describe their color.", images);
            var prompts = Path.Combine(Folder, name + "-prompts.txt");
            Environment.SetEnvironmentVariable(Trace, prompts);
            var labelled = await client.QueryAsync(new Prompt("Look at", Part.Image(images[0]), "and", Part.Image(images[1]))
            {
                Instructions = "Be brief."
            });
            Environment.SetEnvironmentVariable(Trace, null);
            var sent = JsonNode.Parse(File.ReadAllLines(prompts)[^1])!.AsArray()
                .Select(p => (string?)p?["text"] ?? (string?)p?["mimeType"]);
            var sessions = File.ReadAllLines(trace);
            Assert.True(plain.Text.Contains("blue") && typed.Data.Color == "blue" &&
                typed.Usage is { InputTokens: 12, OutputTokens: 3 } &&
                sessions.Length == 3 && sessions.Distinct().Count() == 3,
                name + " sends images over stdin with fresh sessions, attachment-only reads, typed output and usage");
            Assert.True(labelled.Text.Contains("blue") &&
                string.Join("|", sent) == "Be brief.|Look at|image/png|and|image/jpeg",
                name + " gets instructions first, then text and images in order, over ACP");
        }
        finally
        {
            Environment.SetEnvironmentVariable(AcpTrace, null);
            Environment.SetEnvironmentVariable(Trace, null);
        }
    }

    [Theory]
    [InlineData("unsupported", "CLI image input unavailable")]
    [InlineData("incomplete", "Incomplete ACP response")]
    public async Task AFailedImageRequestFallsBack(string scenario, string status)
    {
        var images = await Images();
        try
        {
            Environment.SetEnvironmentVariable(AcpTest, scenario);
            using var http = new HttpClient(new Stub((_, _) => Ok("""{"done":true,"message":{"content":"fallback"}}""")));
            var result = await new HerrickAI(new() { Gemini = Cli(), Ollama = new("local-model", Local: new()) }, http)
                .QueryAsync("Look at these images.", images);
            Assert.True(result.Provider == "ollama" && result.Attempts.Count == 2 && result.Attempts[0].Status == status,
                "Unavailable or incomplete CLI image responses fall back");
            if (scenario == "incomplete")
                Assert.True(result.Attempts[0].Usage?.InputTokens == 12, "Failed ACP responses retain reported token usage");
        }
        finally { Environment.SetEnvironmentVariable(AcpTest, null); }
    }

    [Fact]
    public async Task CancellingStopsTheCliPromptly()
    {
        var images = await Images();
        try
        {
            Environment.SetEnvironmentVariable(AcpTest, "wait");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var timer = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new HerrickAI(new() { Gemini = Cli(), FetchQuota = false }).QueryAsync("Look at these images.", images, cancel.Token));
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), "Cancelling an ACP image request stops its process promptly");
        }
        finally { Environment.SetEnvironmentVariable(AcpTest, null); }
    }
}
