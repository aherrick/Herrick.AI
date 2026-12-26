using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.AI.Providers;

namespace Herrick.AI;

/// <summary>
/// Sends prompts to Herrick.AI.Desktop on this computer. It answers with the connections in this app's settings, sent
/// with every request. Apps share what the Desktop learns about each plan and key, and its dashboard shows what each
/// one used. Answers, attempts and errors are the same as <see cref="HerrickAI"/>'s, and a prompt sent while the
/// Desktop isn't running throws <see cref="UnavailableException"/> too. Create one and keep it.
/// </summary>
/// <example><code>
/// var ai = new HerrickDesktop("my-app");
/// var house = await ai.QueryAsync&lt;House&gt;("Describe this house.", ["front.jpg"]);
/// </code></example>
public sealed class HerrickDesktop : HerrickClient
{
    /// <summary>Where Herrick.AI.Desktop listens, unless its appsettings.json says otherwise.</summary>
    public static readonly Uri DefaultUrl = new("http://localhost:7341/");

    static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    readonly string app;
    readonly Uri url;
    readonly HttpClient http;
    // The settings made in code, as JSON. Null when they're read from SettingsPath.
    readonly string? settings;

    /// <summary>Talks to Herrick.AI.Desktop for an app, which its dashboard shows by name, with the app's ai.json.</summary>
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

    /// <summary>Talks to Herrick.AI.Desktop for an app, with these settings instead of its ai.json.</summary>
    /// <param name="app">This app's name, such as "my-app".</param>
    /// <param name="settings">This app's settings, made in code or read with <see cref="Settings.Parse"/>.</param>
    /// <param name="url">Where Herrick.AI.Desktop listens, when it isn't <see cref="DefaultUrl"/>.</param>
    /// <param name="http">Your own <see cref="HttpClient"/>. An answer can take minutes, so give it a long timeout.</param>
    public HerrickDesktop(string app, Settings settings, Uri? url = null, HttpClient? http = null) : this(app, url, http)
    {
        ArgumentNullException.ThrowIfNull(settings);
        this.settings = settings.ToJson();
    }

    /// <summary>
    /// This app's ai.json, unless it gave its settings in code. It is read for each request, so an edit applies to the
    /// next prompt, and its keys stay the ${NAME} written, which the Desktop fills in. By default, ai.json in the
    /// working directory, or else beside the app.
    /// </summary>
    public string SettingsPath { get; init; } = Settings.AppFile();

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
            var connections = await response.Content.ReadFromJsonAsync<Reading[]>(Call.Wire, ct) ?? [];
            // An older Desktop doesn't say which day a budget starts over, which was always the 1st.
            return [.. connections.Select(c => new Availability(
                new Route(c.Provider, c.Mode, c.Model, c.Effort, c.AllowPayAsYouGo, Price: c.Price,
                    MonthlyBudget: c.MonthlyBudget, ReservePercent: c.ReservePercent, BudgetResetsOn: c.BudgetResetsOn ?? 1)
                    { Id = c.Id },
                c.Status, c.RetryAt, c.Limits ?? [], c.CheckedAt, c.MonthlyBudget == null ? null : c.SpentThisMonth,
                c.MonthlyBudget == null ? null : c.BudgetResetsAt, c.Resets))];
        }
    }

    // The message of an OpenAI-style error, if the body is one.
    static string? ErrorMessage(string raw)
    {
        try { return (string?)JsonNode.Parse(raw)?["error"]?["message"]; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // One connection as /api/connections reports it.
    sealed record Reading(string Id, string Provider, string Mode, string Model, string? Effort, bool AllowPayAsYouGo,
        int ReservePercent, Price? Price, decimal? MonthlyBudget, string Status, DateTimeOffset? RetryAt,
        DateTimeOffset? CheckedAt, IReadOnlyList<Limit>? Limits, decimal? SpentThisMonth, int? BudgetResetsOn,
        DateTimeOffset? BudgetResetsAt, SavedResets? Resets);

    // With a stream, the Desktop sends the answer as it is written.
    private protected override async Task<Result> SendOnceAsync(Prompt prompt, Action<string>? read, Action<string>? stream,
        CancellationToken ct)
    {
        JsonNode? schema = null;
        if (prompt.Schema != null)
            try { schema = JsonNode.Parse(prompt.Schema); }
            catch (JsonException e) { throw new ArgumentException("Schema is not valid JSON.", nameof(prompt), e); }
        // The OpenAI chat format: instructions as the system message, then the text and images in order.
        var content = await prompt.PartsAsync(ChatCompletions.TextPart, ChatCompletions.ImagePart, ct);
        var body = JsonSerializer.Serialize(new
        {
            messages = ChatCompletions.Messages(prompt.Instructions, content),
            response_format = ChatCompletions.ResponseFormat(schema),
            stream = stream == null ? (bool?)null : true
        }, Call.Wire);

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
            var attempts = doc?["herrick"]?["attempts"]?.Deserialize<Attempt[]>(Call.Wire) ?? [];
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
        var route = new Route(last.Provider ?? "", last.Mode ?? "", (string?)herrick["model"] ?? last.Model ?? "", last.Effort)
            { Id = last.Id };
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
            var attempts = chunk?["herrick"]?["attempts"]?.Deserialize<Attempt[]>(Call.Wire) ?? [];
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
        var json = settings ?? ReadSettings();
        var request = new HttpRequestMessage(method, new Uri(url, path));
        request.Headers.TryAddWithoutValidation("X-Herrick-App", app);
        request.Headers.TryAddWithoutValidation("X-Herrick-Settings", json);
        return request;
    }

    // The app's ai.json as one line of JSON for a header, without its comments: plain ASCII, as non-ASCII is escaped.
    string ReadSettings()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath), Settings.Document);
            return JsonSerializer.Serialize(document.RootElement);
        }
        catch (JsonException e) { throw new JsonException($"{SettingsPath} is not valid JSON: {e.Message}", e); }
    }
}
