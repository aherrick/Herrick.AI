using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI.Providers;

namespace Herrick.AI.Tests;

/// <summary>
/// ChatGPT in Edge, with a stand-in for the EdgeChat extension: each side proves it knows the secret in pair.js, and
/// then prompts go over for their answers, one at a time, in one chat unless each is to start its own.
/// </summary>
public class ChatGPTTests : OfflineTest
{
    const string Secret = "0123456789ABCDEF";
    static readonly Uri Edge;

    static ChatGPTTests()
    {
        // Herrick.AI.Desktop may be listening on the usual port, for the real extension.
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        ChatGPTBrowser.Port = ((IPEndPoint)free.LocalEndpoint).Port;
        Edge = new($"ws://127.0.0.1:{ChatGPTBrowser.Port}/edge");
    }

    public ChatGPTTests()
    {
        File.WriteAllText(Path.Combine(Folder, "pair.js"), $"const secret = '{Secret}';");
        WaitUntilGone();
    }

    HerrickAI ChatGPT(string settings = """ "model": "chatgpt" """, int timeoutSeconds = 300, Clock? clock = null) =>
        new(Settings.Parse($$"""
            {
              "timeoutSeconds": {{timeoutSeconds}},
              "chatgpt": { {{settings}}, "extension": {{JsonSerializer.Serialize(Folder)}} }
            }
            """)) { Clock = clock ?? new() };

    [Fact]
    public async Task TheExtensionAnswersOnceEachSideHasProvedItself()
    {
        var image = Path.Combine(Folder, "front.png");
        await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var clock = new Clock();
        var ai = ChatGPT(clock: clock);
        var asked = ai.QueryAsync(new Prompt("Describe it:", Part.Image(image)) { Instructions = "Be brief." });

        using var edge = await ConnectAsync();
        var nonce = await ReadAsync(edge);
        var client = Guid.NewGuid().ToString();
        await SendAsync(edge, client + "." + Sign("client" + nonce + client));
        Assert.True(await ReadAsync(edge) == Sign("server" + nonce + client), "Herrick.AI proves it knows the secret too");

        var question = JsonNode.Parse(await ReadAsync(edge))!;
        var id = (string)question["id"]!;
        var text = ((string?)question["question"])?.ReplaceLineEndings("\n");
        Assert.True(text == "Be brief.\n\nDescribe it:\n[Attached image 1]\n" &&
            question["images"] is JsonArray and [{ } attached] && (string?)attached["name"] == "1-front.png" &&
            (string?)attached["type"] == "image/png" && (string?)attached["data"] == "AQID" &&
            (int?)question["timeoutSeconds"] == 300 && question["chat"] == null && question["model"] == null &&
            question["effort"] == null,
            "A new chat gets the text, which notes where the image goes, the image as a file, and how long it has, and " +
            "the page keeps its model");
        await SendAsync(edge, "ping");
        await SendAsync(edge, $$"""{"id":"{{id}}","progress":"Opening a fresh chat"}""");
        await SendAsync(edge, """{"id":"another","answer":"Not this one."}""");
        await SendAsync(edge, $$"""{"id":"{{id}}","answer":"A small house.","chat":"c1"}""");
        Assert.True(await asked is { Text: "A small house.", Model: "chatgpt", Route.Id: "chatgpt-browser" },
            "Pings, other messages and other prompts' answers are passed over, and the answer is what the page said");

        using var page = new ClientWebSocket();
        page.Options.CollectHttpResponseDetails = true;
        page.Options.SetRequestHeader("Origin", "https://chatgpt.com");
        await Assert.ThrowsAnyAsync<WebSocketException>(() => page.ConnectAsync(Edge, default));
        using var impostor = await ConnectAsync();
        var challenge = await ReadAsync(impostor);
        await SendAsync(impostor, client + "." + Sign("client" + challenge + client, "not the secret"));
        await Assert.ThrowsAsync<WebSocketException>(() => ReadAsync(impostor));
        Assert.True(page.HttpStatusCode == HttpStatusCode.Forbidden,
            "Only an extension may connect, and only with the secret, so a page and an impostor are turned away");

        var failed = ai.QueryAsync("Again?");
        question = await ReplyAsync(edge, """{"error":"No unique prompt box. Nothing sent."}""");
        var error = await Assert.ThrowsAsync<UnavailableException>(() => failed);
        Assert.True((string?)question["chat"] == "c1" &&
            error.Attempts is [{ Status: "No unique prompt box. Nothing sent.", RetryAt: not null }],
            "The extension that proved itself takes the next prompt to the same chat, and what went wrong is its status");

        clock.Time = clock.Time.AddSeconds(301);
        var retried = ai.QueryAsync("Once more?");
        question = await ReplyAsync(edge, """{"answer":"Yes.","chat":"c2"}""");
        Assert.True(await retried is { Text: "Yes." } && question["chat"] == null,
            "Once its cooldown is over, the prompt after one that went wrong starts a new chat");

        var fresh = ChatGPT(""" "model": "chatgpt", "newChat": true """);
        var first = fresh.QueryAsync("New?");
        await ReplyAsync(edge, """{"answer":"Yes.","chat":"c3"}""");
        await first;
        var second = fresh.QueryAsync("New again?");
        question = await ReplyAsync(edge, """{"answer":"Yes.","chat":"c4"}""");
        Assert.True(await second is { Text: "Yes." } && question["chat"] == null,
            "With newChat, every prompt starts a new chat");

        // The page shows a reply as Markdown, where a quote in a JSON string loses its backslash. The extension reads a
        // code block as it was written, in its fences.
        var json = fresh.QueryAsync(new Prompt("Describe it.") { Schema = """{"type":"object"}""" });
        question = await ReplyAsync(edge, """{"answer":"Here it is:\n\n```\n{\"notes\":\"a \\\"bay\\\" window\"}\n```"}""");
        Assert.True(((string?)question["question"])?.EndsWith("\nPut the JSON in a ```json code block.") == true &&
            (await json).AsJson() == """{"notes":"a \"bay\" window"}""",
            "JSON is asked for in a code block, and read from it");

        // Edge closes between prompts, and its extension connects again once it's back.
        edge.Abort();
        WaitUntilGone();
        var waited = fresh.QueryAsync("Still there?");
        using var back = await PairAsync();
        await ReplyAsync(back, """{"answer":"Yes."}""");
        Assert.True(await waited is { Text: "Yes." },
            "A prompt sent while the extension is gone waits for it to connect again, instead of failing");
    }

    [Fact]
    public async Task ThePageChoosesTheModelAndEffortTheSettingsName()
    {
        var asked = ChatGPT(""" "model": "gpt-6.3-astra", "effort": "high" """).QueryAsync("Hello?");
        using var edge = await PairAsync();
        var question = await ReplyAsync(edge, """{"answer":"Hello."}""");
        Assert.True((string?)question["model"] == "gpt-6.3-astra" && (string?)question["effort"] == "high" &&
            await asked is { Model: "gpt-6.3-astra" });
    }

    [Fact]
    public async Task APromptWaitsForTheOneBeforeItAndThenHasItsWholeTime()
    {
        var hello = ChatGPT().QueryAsync("Hello?");
        using var edge = await PairAsync();
        await ReplyAsync(edge, """{"answer":"Hello."}""");
        await hello;

        var ai = ChatGPT(timeoutSeconds: 2);
        var both = Task.WhenAll(ai.QueryAsync("First?"), ai.QueryAsync("Second?"));
        await ReplyAsync(edge, """{"answer":"Yes."}""", after: 1200);
        await ReplyAsync(edge, """{"answer":"Yes."}""", after: 1200);
        Assert.True((await both).All(result => result.Text == "Yes."),
            "Two prompts at once are answered in turn, though the second has its answer later than its time from the start");

        Task<UnavailableException>[] failing = [.. new[] { "Third?", "Fourth?" }.Select(prompt =>
            Assert.ThrowsAsync<UnavailableException>(() => ai.QueryAsync(prompt)))];
        await ReplyAsync(edge, """{"error":"ChatGPT says: No response."}""");
        var attempts = (await Task.WhenAll(failing)).SelectMany(e => e.Attempts).ToArray();
        Assert.True(attempts.All(a => a.Status == "ChatGPT says: No response.") && attempts.Count(a => a.Skipped) == 1,
            "When one goes wrong, the one waiting behind it moves on to the next connection without being sent");
    }

    static string Sign(string text, string secret = Secret) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(text)));

    // The extension's side, which Herrick.AI listens for from its first prompt on.
    static async Task<ClientWebSocket> ConnectAsync()
    {
        for (var tries = 1; ; tries++)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Origin", "chrome-extension://abcdefghijklmnopabcdefghijklmnop");
            try
            {
                await socket.ConnectAsync(Edge, default);
                return socket;
            }
            catch (WebSocketException) when (tries < 50)
            {
                socket.Dispose();
                await Task.Delay(100);
            }
        }
    }

    // The extension once it's connected and each side has proved itself.
    static async Task<ClientWebSocket> PairAsync()
    {
        var edge = await ConnectAsync();
        var nonce = await ReadAsync(edge);
        await SendAsync(edge, "client." + Sign("client" + nonce + "client"));
        await ReadAsync(edge);
        return edge;
    }

    // A prompt would still go to a connection that has only just ended, such as the one of the test before.
    static void WaitUntilGone() => Assert.True(SpinWait.SpinUntil(() => !ChatGPTBrowser.Connected, 5000),
        "Herrick.AI notices that the extension is gone");

    static Task SendAsync(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, default);

    // The extension's side of a prompt: what it was asked, once it has sent this reply with the prompt's id, after as
    // many milliseconds.
    static async Task<JsonNode> ReplyAsync(WebSocket edge, string reply, int after = 0)
    {
        var question = JsonNode.Parse(await ReadAsync(edge))!;
        await Task.Delay(after);
        var message = JsonNode.Parse(reply)!;
        message["id"] = (string)question["id"]!;
        await SendAsync(edge, message.ToJsonString());
        return question;
    }

    // A test that goes wrong fails in seconds, instead of waiting for a message that won't come.
    static async Task<string> ReadAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        var text = new StringBuilder();
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer, timeout.Token);
            text.Append(Encoding.UTF8.GetString(buffer, 0, part.Count));
        } while (!part.EndOfMessage);
        return text.ToString();
    }
}
