using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Herrick.AI;

/// <summary>
/// What a provider needs for one attempt: the request, the client's limits, HTTP, a scratch folder and CLI helpers.
/// Every attempt gets a new call, so nothing carries over between prompts. When the answer is streamed, the call
/// passes on its text as it arrives.
/// </summary>
internal sealed class Call(HttpClient http, Settings settings, TimeProvider clock, Prompt prompt, string key = "",
    Action<string>? write = null) : IAsyncDisposable
{
    /// <summary>JSON as Herrick.AI writes and reads it over HTTP: web casing, without nulls.</summary>
    public static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    // A CLI must use its own sign-in, so no API key reaches it.
    static readonly string[] VendorKeys = ["OPENAI_API_KEY", "CODEX_API_KEY", "OPENAI_BASE_URL",
        "GEMINI_API_KEY", "GOOGLE_API_KEY", "XAI_API_KEY", "GROK_API_KEY"];
    static readonly string[] LimitWords = ["usage limit", "rate limit", "quota", "rate_limit", "429"];
    // OpenAI-style and Anthropic-style rate-limit headers, by the name inside the header.
    static readonly (string Name, LimitUnit Unit)[] RateLimits =
        [("requests", LimitUnit.Requests), ("tokens", LimitUnit.Tokens),
         ("input-tokens", LimitUnit.Tokens), ("output-tokens", LimitUnit.Tokens)];

    DirectoryInfo? folder;
    JsonNode? schema;

    /// <summary>What a provider without a schema option is told, followed by the schema.</summary>
    public const string SchemaInstruction = "Return only JSON matching this schema.";

    public Prompt Prompt => prompt;
    public string Key => key;
    public TimeSpan Timeout => TimeSpan.FromSeconds(settings.TimeoutSeconds);
    public TimeProvider Clock => clock;
    public DateTimeOffset Now => clock.GetUtcNow();
    public DateTimeOffset Later => Now.AddSeconds(settings.CooldownSeconds);
    public string Folder => (folder ??= Directory.CreateTempSubdirectory("herrick-ai-")).FullName;
    public JsonNode? Schema => prompt.Schema == null ? null : schema ??= JsonNode.Parse(prompt.Schema);
    /// <summary>True when the answer is read as it is written, so a provider that can stream it should.</summary>
    public bool Streams => write != null;

    /// <summary>Passes on the next piece of a streamed answer.</summary>
    public void Write(string text)
    {
        if (text.Length > 0) write?.Invoke(text);
    }

    public async ValueTask DisposeAsync()
    {
        // A CLI that was just stopped can hold a file open a moment longer, so the folder gets a few tries.
        for (var wait = 100; folder != null; wait *= 2)
        {
            try { folder.Delete(true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && wait <= 800) { await Task.Delay(wait); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        }
    }

    // ---- Prompt ----

    /// <summary>
    /// The whole prompt as plain text: instructions first, then the text with a note where each image goes, then the
    /// schema if there is one, unless the provider takes the schema on its own.
    /// </summary>
    public string TextPrompt(bool withSchema = true)
    {
        var text = new StringBuilder();
        if (prompt.Instructions is { } instructions) text.AppendLine(instructions).AppendLine();
        var images = 0;
        foreach (var part in prompt.Parts) text.AppendLine(part.Value ?? $"[Attached image {++images}]");
        if (withSchema && prompt.Schema != null) text.AppendLine(SchemaInstruction).AppendLine(prompt.Schema);
        return text.ToString();
    }

    public sealed record Image(string Mime, string Data)
    {
        public string Url => $"data:{Mime};base64,{Data}";
    }

    /// <summary>Builds a provider's content list, in prompt order. Instructions are not part of it.</summary>
    public async Task<List<object>> PartsAsync(Func<string, object> text, Func<Image, object> image, CancellationToken ct)
    {
        var parts = new List<object>();
        foreach (var part in prompt.Parts)
            parts.Add(part.ImagePath is { } path
                ? image(new(Mime(path), Convert.ToBase64String(await File.ReadAllBytesAsync(path, ct))))
                : text(part.Value!));
        return parts;
    }

    public static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpeg" or ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => throw new ArgumentException("Use JPEG, PNG or WebP images.")
    };

    // ---- HTTP ----

    /// <summary>Reads JSON from an API, sent with its headers. A failure is a miss, as it is for a post.</summary>
    public async Task<JsonNode> GetAsync(string url, CancellationToken ct, params (string Name, string Value)[] headers) =>
        JsonNode.Parse(await RequestAsync(HttpMethod.Get, url, null, ct, headers))
            ?? throw new JsonException("Empty response.");

    /// <summary>
    /// Sends a request with its headers, and reads the answer's text. It gets the time a connection has to answer, so
    /// one that hangs can't hold up a batch, which waits far longer. A failure is a miss, as it is for a post.
    /// </summary>
    public async Task<string> RequestAsync(HttpMethod method, string url, HttpContent? content, CancellationToken ct,
        params (string Name, string Value)[] headers)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var message = new HttpRequestMessage(method, url) { Content = content };
        using var response = await SendAsync(message, headers, timeout.Token);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>
    /// Posts JSON and parses the answer. With a stream, the answer is read as it arrives, as server-sent events or a
    /// JSON object per line, and its text passed on piece by piece. Rate-limit headers become the reply's limits, on
    /// success or failure. Auth, billing, rate and server errors carry a retry time; a rejected request does not.
    /// </summary>
    public async Task<Reply> PostAsync(string url, object body, Func<JsonNode, Reply> parse, Streamed? stream,
        CancellationToken ct, params (string Name, string Value)[] headers)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: Wire) };
        using var response = await SendAsync(message, headers, ct);
        var limits = ReadRateLimits(response);
        try
        {
            var doc = stream == null
                ? JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? throw new JsonException("Empty response.")
                : await ReadStreamAsync(response, stream, ct);
            return parse(doc) with { Limits = limits };
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentOutOfRangeException or FormatException)
        {
            throw new Miss("unexpected response", limits: limits);
        }
    }

    // Sends a request with its headers. A failure is a miss, with the rate-limit headers that came with it.
    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, (string Name, string Value)[] headers,
        CancellationToken ct)
    {
        foreach (var (name, value) in headers) message.Headers.Add(name, value);
        var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var raw = await response.Content.ReadAsStringAsync(ct);
            var code = (int)response.StatusCode;
            var noCredit = raw.Contains("credit balance is too low", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase);
            var retry = response.Headers.RetryAfter;
            var until = retry?.Date ?? Now + (retry?.Delta ?? TimeSpan.FromSeconds(settings.CooldownSeconds));
            throw new Miss(noCredit ? "insufficient quota" : Refused(code, raw),
                noCredit || code is 401 or 402 or 403 or 408 or 429 or >= 500 ? until : null, ReadRateLimits(response));
        }
    }

    // "HTTP 400", and for a request the API turned down, the reason it gave, on one line and cut short. A sign-in error
    // keeps only its code, as its message can repeat part of the key.
    static string Refused(int code, string raw)
    {
        string? reason = null;
        if (code is >= 400 and < 500 and not (401 or 403))
            try
            {
                var error = (JsonNode.Parse(raw) as JsonObject)?["error"];
                var message = error is JsonObject details ? details["message"] : error;
                if (message?.GetValueKind() == JsonValueKind.String) reason = message.GetValue<string>();
            }
            catch (JsonException) { }
        return string.IsNullOrWhiteSpace(reason) ? $"HTTP {code}" : $"HTTP {code}: {OneLine(reason)}";
    }

    /// <summary>A reason a provider gave, on one line and cut short, as an attempt's status holds it.</summary>
    public static string OneLine(string reason)
    {
        reason = string.Join(' ', reason.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return reason.Length > 200 ? reason[..199] + "…" : reason;
    }

    // Each event's JSON, from a "data:" line of server-sent events or a line of its own. Blank lines, event names and
    // the closing [DONE] are not JSON, so they are passed over.
    async Task<JsonNode> ReadStreamAsync(HttpResponseMessage response, Streamed stream, CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var data = line.StartsWith("data:", StringComparison.Ordinal) ? line[5..].TrimStart() : line;
            if (data.StartsWith('{')) stream.Read(JsonNode.Parse(data)!, this);
        }
        return stream.Whole ?? throw new IOException("The answer stopped before it began.");
    }

    IReadOnlyList<Limit>? ReadRateLimits(HttpResponseMessage response)
    {
        string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        var limits = new List<Limit>();
        foreach (var (name, unit) in RateLimits)
        {
            var remaining = Header($"x-ratelimit-remaining-{name}") ?? Header($"anthropic-ratelimit-{name}-remaining");
            if (!double.TryParse(remaining, NumberStyles.Float, CultureInfo.InvariantCulture, out var left)) continue;
            var reset = Header($"x-ratelimit-reset-{name}") ?? Header($"anthropic-ratelimit-{name}-reset");
            limits.Add(new(name.Replace('-', ' '), left, unit, Limit.ParseReset(reset, Now)));
        }
        return limits.Count == 0 ? null : limits;
    }

    // ---- CLIs ----

    /// <summary>
    /// Starts a CLI in this call's scratch folder, without any API keys in its environment, and with any variables
    /// the provider sets.
    /// </summary>
    public Process Start(string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(Resolve(exe))
        {
            WorkingDirectory = Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var name in VendorKeys.Concat(settings.KeyVariables)) start.Environment.Remove(name);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        return Process.Start(start) ?? throw new Miss("CLI not found", Later);
    }

    /// <summary>
    /// Runs a CLI to completion, with any variables the provider sets. A failed run is a miss; one that mentions a
    /// limit is marked limited.
    /// </summary>
    public async Task<(string Out, string Err)> RunAsync(string exe, IEnumerable<string> args, string stdin,
        CancellationToken ct, IReadOnlyDictionary<string, string>? environment = null)
    {
        using var process = Start(exe, args, environment);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            if (stdin.Length > 0) await process.StandardInput.WriteAsync(stdin.AsMemory(), ct);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            string output = await stdout, error = await stderr;
            if (process.ExitCode == 0) return (output, error);
            var limited = LimitWords.Any(word => (error + output).Contains(word, StringComparison.OrdinalIgnoreCase));
            throw new Miss(limited ? "CLI limit" : $"CLI exit {process.ExitCode}", Later, limited: limited);
        }
        finally { Stop(process); }
    }

    /// <summary>The JSON objects in output of one per line, such as a CLI's or a batch's results.</summary>
    public static IEnumerable<JsonNode> JsonLines(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.StartsWith('{') && JsonNode.Parse(line) is { } item)
                yield return item;
    }

    public static void Stop(Process process)
    {
        if (!process.HasExited) try { process.Kill(true); } catch (InvalidOperationException) { }
    }

    // Visual Studio can keep an older PATH when a CLI was installed after the IDE started.
    static string Resolve(string exe) =>
        !OperatingSystem.IsWindows() || Path.GetFileName(exe) != exe ? exe : OnPath(exe) ?? exe;

    /// <summary>Where a CLI is on the PATH, or null. On Windows the user's PATH counts too, and a bare name means its .exe.</summary>
    public static string? OnPath(string exe)
    {
        var name = OperatingSystem.IsWindows() && !Path.HasExtension(exe) ? exe + ".exe" : exe;
        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User })
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH", scope) ?? "").Split(Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries))
            {
                var folder = Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"'));
                if (Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, name)))
                    return Path.Combine(folder, name);
            }
        return null;
    }
}
