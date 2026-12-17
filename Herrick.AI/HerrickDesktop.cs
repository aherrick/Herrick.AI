using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Herrick.AI.Providers;

namespace Herrick.AI;

/// <summary>
/// Sends prompts to Herrick.AI.Desktop on this computer. It answers with the connections in this app's own ai.json,
/// sent with every request, or in the Desktop's own when the app has none. Apps share what the Desktop learns about
/// each plan and key, and its dashboard shows what each one used. Answers, attempts and errors are the same as
/// <see cref="HerrickAI"/>'s. Create one and keep it.
/// </summary>
/// <example><code>
/// var ai = new HerrickDesktop("my-app");
/// var house = await ai.QueryAsync&lt;House&gt;("Describe this house.", ["front.jpg"]);
/// </code></example>
public sealed class HerrickDesktop
{
    /// <summary>Where Herrick.AI.Desktop listens, unless its settings say otherwise.</summary>
    public static readonly Uri DefaultUrl = new("http://localhost:7341/");

    static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    static readonly JsonDocumentOptions Comments = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    readonly string app;
    readonly Uri url;
    readonly HttpClient http;
    readonly ConcurrentDictionary<Type, TypedSchema> schemas = new();

    /// <summary>Talks to Herrick.AI.Desktop for an app, which its dashboard shows by name.</summary>
    /// <param name="app">This app's name, such as "my-app".</param>
    /// <param name="url">Where Herrick.AI.Desktop listens, when it isn't <see cref="DefaultUrl"/>.</param>
    /// <param name="http">Your own <see cref="HttpClient"/>. An answer can take minutes, so give it a long timeout.</param>
    public HerrickDesktop(string app, Uri? url = null, HttpClient? http = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(app);
        this.app = app.Trim();
        this.url = url ?? DefaultUrl;
        this.http = http ?? SharedHttp;
    }

    /// <summary>
    /// When no connection can be tried, as when every allowance is used up or Herrick.AI.Desktop isn't running, wait
    /// until one can, and send the prompt then, instead of throwing <see cref="UnavailableException"/>. It still
    /// throws when a connection was tried and failed, or when none says when it can be tried again. Off by default.
    /// Cancel to stop waiting.
    /// </summary>
    public bool WaitForAvailability { get; set; }
    /// <summary>The clock for waiting. Replace it only in tests.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>
    /// This app's own ai.json, sent with every request so the Desktop answers with its connections. It is read each
    /// time, so an edit applies to the next prompt, and its keys stay the ${NAME} written, which the Desktop fills in.
    /// By default, ai.json in the working directory or beside the app. Null, or a file that isn't there: the Desktop's
    /// own settings.
    /// </summary>
    public string? SettingsPath { get; init; } = Settings.AppFile();

    /// <summary>Sends a prompt.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the Desktop isn't running. Its attempts say why.</exception>
    public Task<Result> QueryAsync(string prompt, CancellationToken ct = default) =>
        SendAsync(Prompt.From(prompt), null, null, ct);

    /// <summary>Sends a prompt followed by images: JPEG, PNG or WebP files.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the Desktop isn't running. Its attempts say why.</exception>
    public Task<Result> QueryAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        SendAsync(Prompt.From(prompt, images), null, null, ct);

    /// <summary>Sends text and images in your order, with any instructions and JSON schema.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the Desktop isn't running. Its attempts say why.</exception>
    public Task<Result> QueryAsync(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return SendAsync(prompt, null, null, ct);
    }

    /// <summary>
    /// Sends a prompt, and returns the answer as it is written. A connection that can't stream, such as Codex, gives
    /// its answer in one piece.
    /// </summary>
    public ResultStream StreamAsync(string prompt, CancellationToken ct = default) => Stream(Prompt.From(prompt), ct);

    /// <summary>Sends a prompt followed by images, and returns the answer as it is written.</summary>
    public ResultStream StreamAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        Stream(Prompt.From(prompt, images), ct);

    /// <summary>
    /// Sends text and images in your order, with any instructions, and returns the answer as it is written. A JSON
    /// answer must be read whole, so leave the schema out.
    /// </summary>
    public ResultStream StreamAsync(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return Stream(prompt, ct);
    }

    ResultStream Stream(Prompt prompt, CancellationToken ct)
    {
        HerrickAI.Validate(prompt);
        if (prompt.Schema != null) throw new ArgumentException("A JSON answer must be read whole: use QueryAsync for one.");
        return new((write, token) => SendAsync(prompt, null, write, token), ct);
    }

    /// <summary>Asks for a <typeparamref name="T"/>: its JSON schema is enforced, and the answer read into one.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the Desktop isn't running. Its attempts say why.</exception>
    public Task<Result<T>> QueryAsync<T>(string prompt, CancellationToken ct = default) =>
        QueryAsync<T>(Prompt.From(prompt), ct);

    /// <summary>Asks for a <typeparamref name="T"/> about a prompt followed by images.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the Desktop isn't running. Its attempts say why.</exception>
    public Task<Result<T>> QueryAsync<T>(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        QueryAsync<T>(Prompt.From(prompt, images), ct);

    /// <summary>Asks for a <typeparamref name="T"/> about text and images in your order. Leave the prompt's schema out.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the Desktop isn't running. Its attempts say why.</exception>
    public async Task<Result<T>> QueryAsync<T>(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Schema != null) throw new ArgumentException("Leave Schema out when asking for a type: the type is the schema.");
        var schema = schemas.GetOrAdd(typeof(T), type => new TypedSchema(type));
        T data = default!;
        var result = await SendAsync(prompt with { Schema = schema.Json }, json => data = schema.Read<T>(json), null, ct);
        return new(result, data);
    }

    /// <summary>
    /// What each connection this app's prompts would go to has left, in the order tried, without sending a prompt.
    /// Free checks over a minute old run first, or all of them with <paramref name="refresh"/>.
    /// </summary>
    /// <exception cref="HttpRequestException">Herrick.AI.Desktop isn't running.</exception>
    /// <exception cref="ArgumentException">Herrick.AI.Desktop refused this app's ai.json. The message says why.</exception>
    public async Task<IReadOnlyList<Availability>> GetAvailabilityAsync(bool refresh = false, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Get, refresh ? "api/connections?refresh=true" : "api/connections");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct); }
        catch (HttpRequestException e) when (e.StatusCode == null && !ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"Herrick.AI.Desktop isn't running at {url}.", e);
        }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.BadRequest)
                throw new ArgumentException(ErrorMessage(await response.Content.ReadAsStringAsync(ct)) ??
                    "Herrick.AI.Desktop refused the request.");
            response.EnsureSuccessStatusCode();
            var connections = await response.Content.ReadFromJsonAsync<Reading[]>(Json, ct) ?? [];
            // An older Desktop doesn't say which day a budget starts over, which was always the 1st.
            return connections.Select(c => new Availability(
                new Route(c.Provider, c.Mode, c.Model, c.Effort, c.AllowPayAsYouGo, Price: c.Price,
                    MonthlyBudget: c.MonthlyBudget, ReservePercent: c.ReservePercent, BudgetResetsOn: c.BudgetResetsOn ?? 1)
                    { Account = c.Account ?? 1 },
                c.Status, c.RetryAt, c.Limits ?? [], c.CheckedAt, c.MonthlyBudget == null ? null : c.SpentThisMonth,
                c.MonthlyBudget == null ? null : c.BudgetResetsAt)).ToArray();
        }
    }

    // The message of an OpenAI-style error, if the body is one.
    static string? ErrorMessage(string raw)
    {
        try { return (string?)JsonNode.Parse(raw)?["error"]?["message"]; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // One connection as /api/connections reports it.
    sealed record Reading(string Provider, string Mode, string Model, string? Effort, bool AllowPayAsYouGo,
        int ReservePercent, Price? Price, decimal? MonthlyBudget, string Status, DateTimeOffset? RetryAt,
        DateTimeOffset? CheckedAt, IReadOnlyList<Limit>? Limits, decimal? SpentThisMonth, int? BudgetResetsOn,
        DateTimeOffset? BudgetResetsAt, int? Account = null);

    // With a stream, the Desktop sends the answer as it is written, and its text goes to the stream.
    async Task<Result> SendAsync(Prompt prompt, Action<string>? read, Action<string>? stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        HerrickAI.Validate(prompt);
        JsonNode? schema = null;
        if (prompt.Schema != null)
            try { schema = JsonNode.Parse(prompt.Schema); }
            catch (JsonException e) { throw new ArgumentException("Schema is not valid JSON.", nameof(prompt), e); }
        // The OpenAI chat format: instructions as the system message, then the text and images in order.
        var content = new List<object>();
        foreach (var part in prompt.Parts)
            content.Add(part.ImagePath is { } path
                ? ChatCompletions.ImagePart(new(Call.Mime(path), Convert.ToBase64String(await File.ReadAllBytesAsync(path, ct))))
                : ChatCompletions.TextPart(part.Value!));
        var body = JsonSerializer.Serialize(new
        {
            model = "herrick-ai",
            messages = ChatCompletions.Messages(prompt.Instructions, content),
            response_format = schema == null ? null : new
            {
                type = "json_schema", json_schema = new { name = "answer", strict = true, schema }
            },
            stream = stream == null ? (bool?)null : true
        }, Json);

        while (true)
        {
            try { return await SendOnceAsync(body, read, stream, ct); }
            // Only when nothing was sent: a prompt that failed could fail again each time a connection reopens.
            catch (UnavailableException e) when (WaitForAvailability && e.Attempts.All(a => a.Skipped) &&
                e.RetryAt is { } retry)
            {
                await Task.Delay(HerrickAI.Pause(retry, Clock.GetUtcNow()), Clock, ct);
            }
        }
    }

    async Task<Result> SendOnceAsync(string body, Action<string>? read, Action<string>? stream, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "v1/chat/completions");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        // Nothing was sent to a connection, so it counts as a skip, worth trying again in a minute.
        catch (HttpRequestException) when (!ct.IsCancellationRequested)
        {
            throw new UnavailableException([new Attempt(Guid.NewGuid().ToString("N"), "desktop",
                "Herrick.AI.Desktop not running", Skipped: true, RetryAt: Clock.GetUtcNow().AddMinutes(1))]);
        }
        using (response)
        {
            if (stream != null && response.IsSuccessStatusCode &&
                response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                return await ReadEventsAsync(response, stream, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            JsonNode? doc;
            try { doc = JsonNode.Parse(raw); }
            catch (JsonException) { doc = null; }
            var attempts = doc?["herrick"]?["attempts"]?.Deserialize<Attempt[]>(Json) ?? [];
            var message = (string?)doc?["error"]?["message"];
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK when attempts.Length > 0:
                    var result = Answer((string?)doc!["choices"]?[0]?["message"]?["content"] ?? "", doc["herrick"]!,
                        attempts, (string?)doc["model"]);
                    if (read != null)
                        try { read(result.AsJson()); }
                        catch (Exception e) when (e is Miss or JsonException)
                        {
                            throw new JsonException("The answer doesn't match the type asked for.", e);
                        }
                    return result;
                case HttpStatusCode.BadRequest:
                    throw new ArgumentException(message ?? "Herrick.AI.Desktop refused the request.");
                case HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable when attempts.Length > 0:
                    throw new UnavailableException(attempts);
                default:
                    throw new HttpRequestException($"Herrick.AI.Desktop at {url} answered {(int)response.StatusCode}" +
                        (message == null ? "." : ": " + message), null, response.StatusCode);
            }
        }
    }

    // The answer, from the connection that gave it, as the Desktop names it in its herrick object.
    static Result Answer(string text, JsonNode herrick, Attempt[] attempts, string? model)
    {
        var last = attempts[^1];
        var (provider, mode) = (last.Provider ?? "", last.Mode ?? "");
        // A connection's id ends in its account after the first, as claude-cli-2 does.
        var first = $"{provider}-{mode}-";
        var account = last.Id.StartsWith(first, StringComparison.Ordinal) && int.TryParse(last.Id[first.Length..], out var n)
            ? n : 1;
        var route = new Route(provider, mode, (string?)herrick["model"] ?? last.Model ?? "", last.Effort) { Account = account };
        return new Result(text, route, model ?? last.Model ?? route.Model, attempts, _ => { });
    }

    // The answer's text as it arrives, and in the last chunk, the connection that gave it and every attempt. An error
    // chunk means the answering connection failed partway through.
    async Task<Result> ReadEventsAsync(HttpResponseMessage response, Action<string> stream, CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var text = new StringBuilder();
        Result? answer = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data: {", StringComparison.Ordinal)) continue;
            var chunk = JsonNode.Parse(line["data: ".Length..]);
            var attempts = chunk?["herrick"]?["attempts"]?.Deserialize<Attempt[]>(Json) ?? [];
            if (chunk?["error"] != null)
                throw attempts.Length > 0 ? new UnavailableException(attempts)
                    : new HttpRequestException("Herrick.AI.Desktop stopped the answer: " + (string?)chunk["error"]?["message"]);
            if ((string?)chunk?["choices"]?[0]?["delta"]?["content"] is { Length: > 0 } piece)
            {
                text.Append(piece);
                stream(piece);
            }
            if (attempts.Length > 0) answer = Answer(text.ToString(), chunk!["herrick"]!, attempts, null);
        }
        return answer ?? throw new HttpRequestException(
            $"Herrick.AI.Desktop at {url} ended the answer early. An older Desktop can't stream: update it.");
    }

    HttpRequestMessage Request(HttpMethod method, string path)
    {
        var settings = AppSettings();
        var request = new HttpRequestMessage(method, new Uri(url, path));
        request.Headers.TryAddWithoutValidation("X-Herrick-App", app);
        if (settings != null) request.Headers.TryAddWithoutValidation("X-Herrick-Settings", settings);
        return request;
    }

    // The app's ai.json as one line of JSON for a header, without its comments: plain ASCII, as non-ASCII is escaped.
    // Null when the app has none, so the Desktop's own settings answer.
    string? AppSettings()
    {
        if (SettingsPath is not { } path || !File.Exists(path)) return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), Comments);
            return JsonSerializer.Serialize(document.RootElement);
        }
        catch (JsonException e) { throw new JsonException($"{path} is not valid JSON: {e.Message}", e); }
    }
}
