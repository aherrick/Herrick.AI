using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Herrick.AI.Providers;

/// <summary>
/// ChatGPT at chatgpt.com in your own Edge, through the EdgeChat extension. Herrick.AI listens on 127.0.0.1:51749, the
/// extension connects, and each proves to the other that it knows the secret in the extension's pair.js. Each prompt
/// opens a tab in the extension's own Edge window, on the chat the last answer came from or on a new chat, where its
/// model and effort are chosen, its images attached and its text sent, and the answer is read off the page.
/// </summary>
internal sealed class ChatGPTBrowser(Route route) : Provider(route)
{
    /// <summary>Where Herrick.AI listens for the extension. Tests listen elsewhere, as the Desktop may be running.</summary>
    internal static int Port { get; set; } = 51749;

    /// <summary>Whether the extension is connected. Tests wait for one connection to end before the next.</summary>
    internal static bool Connected => extension != null;

    static readonly SemaphoreSlim OneAtATime = new(1, 1);
    static readonly Lock Starting = new();
    static HttpListener? listener;
    static byte[] secret = [];
    static Extension? extension;
    // The chat the last answer came from, which the next prompt continues. A prompt that goes wrong forgets it, so
    // the next one starts a new chat instead of trying that one again.
    string? chat;

    /// <summary>One Edge and one chat at a time, whichever route asks.</summary>
    public override SemaphoreSlim Turn => OneAtATime;

    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        Listen(call);
        var id = Guid.NewGuid().ToString();
        var question = call.TextPrompt();
        // The answer is read off the page, where Markdown drops the backslash of a quote inside a JSON string. A code
        // block shows it as written.
        if (call.Prompt.Schema != null) question += "Put the JSON in a ```json code block.";
        // Each image is attached as a file, numbered as the text's note for it is. The extension stops waiting a little
        // before this call does, so it can say why.
        var images = await Task.WhenAll(call.Prompt.Parts.Select(part => part.ImagePath).OfType<string>()
            .Select(async (path, i) => new
            {
                name = $"{i + 1}-{Path.GetFileName(path)}", type = Call.Mime(path),
                data = Convert.ToBase64String(await File.ReadAllBytesAsync(path, ct))
            }));
        try
        {
            var connected = await ConnectedAsync(call, ct);
            await SendTextAsync(connected.Socket, JsonSerializer.Serialize(new
            {
                id, question, images, timeoutSeconds = (int)call.Timeout.TotalSeconds,
                chat = Route.NewChat ? null : chat,
                model = Model.Equals("chatgpt", StringComparison.OrdinalIgnoreCase) ? null : Model, effort = Effort
            }), ct);
            chat = null;
            // The answer comes, or why there's none. Anything else is passed over.
            while (true)
            {
                var text = await connected.Said.Reader.ReadAsync(ct);
                if (JsonNode.Parse(text) is not { } message || (string?)message["id"] != id) continue;
                if ((string?)message["error"] is { } error) throw new Miss(error, call.Later);
                if ((string?)message["answer"] is not { } answer) continue;
                chat = (string?)message["chat"];
                return new(answer);
            }
        }
        catch (Exception e) when (e is WebSocketException or ChannelClosedException)
        {
            throw new Miss("Edge disconnected", call.Later);
        }
    }

    // From the first prompt on, with the secret in the extension's pair.js, which is made there if it's missing.
    void Listen(Call call)
    {
        lock (Starting)
        {
            if (listener != null) return;
            var pair = Path.Combine(Home ?? throw new Miss("extension folder unavailable"), "pair.js");
            if (!File.Exists(pair))
                File.WriteAllText(pair, $"const secret = '{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}';");
            secret = Encoding.UTF8.GetBytes(File.ReadAllText(pair).Split('\'')[1]);
            var server = new HttpListener { Prefixes = { $"http://127.0.0.1:{Port}/" } };
            try { server.Start(); }
            catch (HttpListenerException)
            {
                server.Close();
                throw new Miss($"port {Port} in use", call.Later);
            }
            listener = server;
            _ = AcceptAsync(server);
        }
    }

    // The extension connects as Edge starts, every 30 seconds after, and at once when its icon is clicked. When it
    // hasn't in a few seconds and Edge has no window, Edge opens one, minimized: Edge can keep running in the background
    // with no window, and then its extensions don't run.
    static async Task<Extension> ConnectedAsync(Call call, CancellationToken ct)
    {
        for (var second = 0; second < 90; second++)
        {
            if (extension is { } connected) return connected;
            if (second == 3 && OperatingSystem.IsWindows() && !EdgeHasWindow())
                Process.Start(new ProcessStartInfo("msedge")
                    { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized })?.Dispose();
            await Task.Delay(1000, ct);
        }
        throw new Miss("EdgeChat not connected", call.Later);
    }

    static bool EdgeHasWindow()
    {
        var running = Process.GetProcessesByName("msedge");
        var shown = running.Any(each => each.MainWindowHandle != 0);
        foreach (var each in running) each.Dispose();
        return shown;
    }

    // Each connection that proves it's the extension takes the place of any before it.
    static async Task AcceptAsync(HttpListener server)
    {
        while (true) _ = PairAsync(await server.GetContextAsync());
    }

    // From an extension, and each side proves it knows the secret with an HMAC of a nonce. No one waits for this, so a
    // connection that goes wrong is dropped. Once paired, what the extension says is read as it comes, so a connection
    // that ends is noticed before a prompt is sent to it.
    static async Task PairAsync(HttpListenerContext context)
    {
        WebSocket? socket = null;
        Extension? connected = null;
        try
        {
            if (!context.Request.IsWebSocketRequest || context.Request.Url?.AbsolutePath != "/edge" ||
                context.Request.Headers["Origin"]?.StartsWith("chrome-extension://", StringComparison.Ordinal) != true)
            {
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }
            socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await SendTextAsync(socket, nonce, timeout.Token);
            if ((await ReadTextAsync(socket, timeout.Token)).Split('.') is not [var client, var proof] ||
                proof != Sign("client" + nonce + client))
            {
                socket.Abort();
                return;
            }
            await SendTextAsync(socket, Sign("server" + nonce + client), timeout.Token);
            connected = new(socket, Channel.CreateUnbounded<string>());
            Interlocked.Exchange(ref extension, connected)?.Socket.Abort();
            while (true)
            {
                // It pings every 20 seconds, so a minute without a word means it's gone.
                using var quiet = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                var text = await ReadTextAsync(socket, quiet.Token);
                if (text != "ping") connected.Said.Writer.TryWrite(text);
            }
        }
        catch (Exception e) when (e is WebSocketException or HttpListenerException or OperationCanceledException
            or IOException)
        {
            socket?.Abort();
            if (connected == null) return;
            connected.Said.Writer.TryComplete();
            Interlocked.CompareExchange(ref extension, null, connected);
        }
    }

    // The extension while it's connected, with what it has said that no prompt has read yet.
    sealed record Extension(WebSocket Socket, Channel<string> Said);

    static string Sign(string text) => Convert.ToHexString(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(text)));

    static Task SendTextAsync(WebSocket socket, string text, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    static async Task<string> ReadTextAsync(WebSocket socket, CancellationToken ct)
    {
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        WebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer, ct);
            if (part.MessageType != WebSocketMessageType.Text) throw new WebSocketException("Edge closed the connection.");
            data.Write(buffer, 0, part.Count);
            if (data.Length > 4_000_000) throw new IOException("The answer is over 4 MB.");
        } while (!part.EndOfMessage);
        return Encoding.UTF8.GetString(data.ToArray());
    }
}
