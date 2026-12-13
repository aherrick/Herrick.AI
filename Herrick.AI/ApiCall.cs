using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Herrick.AI;

internal sealed class ApiCall(HttpClient http, Request request, string key, Settings settings, TimeProvider clock)
{
    static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public Request Request => request;
    public CliCall CreateCli() => new(request, settings, clock);
    public async Task<JsonNode?> GetAsync(string url, CancellationToken ct) =>
        JsonNode.Parse(await http.GetStringAsync(url, ct));

    public string Key => key;
    public int MaxOutputTokens => request.MaxOutputTokens is > 0
        ? Math.Min(settings.MaxOutputTokens, request.MaxOutputTokens.Value) : settings.MaxOutputTokens;
    public string? Instructions => string.IsNullOrWhiteSpace(request.Instructions) ? null : request.Instructions;
    public JsonNode? Schema { get; } = request.Schema == null ? null : JsonNode.Parse(request.Schema);

    public static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpeg" or ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => throw new ArgumentException("Use JPEG, PNG or WebP images.")
    };

    internal record Image(string Mime, string Data)
    {
        public string Url => $"data:{Mime};base64,{Data}";
    }

    public async Task<List<object>> PartsAsync(Func<string, object> text, Func<Image, object> image, CancellationToken ct)
    {
        var parts = new List<object>();
        foreach (var part in request.Parts)
        {
            if (part.ImagePath is not { } path)
            {
                parts.Add(text(part.Text!));
                continue;
            }
            var bytes = await File.ReadAllBytesAsync(path, ct);
            parts.Add(image(new(Mime(path), Convert.ToBase64String(bytes))));
        }
        return parts;
    }

    public static string Text(JsonNode? blocks) => string.Concat(blocks?.AsArray()
        .Where(b => b?["thought"]?.GetValue<bool>() != true)
        .Select(b => b?["text"]?.GetValue<string>()) ?? []);

    public async Task<Reply> PostAsync(string endpoint, object body, Func<JsonNode, Reply> parse,
        CancellationToken ct, params (string Name, string Value)[] headers)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            { Content = JsonContent.Create(body, options: Wire) };
        foreach (var (name, value) in headers) req.Headers.Add(name, value);

        using var response = await http.SendAsync(req, ct);
        string? H(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        var limits = new List<Limit>();
        foreach (var unit in new[] { "requests", "tokens", "input-tokens", "output-tokens" })
        {
            if (H($"x-ratelimit-remaining-{unit}") is { } left)
                limits.Add(new(unit, left, H($"x-ratelimit-reset-{unit}")));
            if (H($"anthropic-ratelimit-{unit}-remaining") is { } value)
                limits.Add(new(unit, value, H($"anthropic-ratelimit-{unit}-reset")));
        }
        var info = limits.Count == 0 ? null : limits.ToArray();
        var raw = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            int code = (int)response.StatusCode;
            bool credit = raw.Contains("credit balance is too low", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase);
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? TimeSpan.FromSeconds(settings.CooldownSeconds);
            var until = retry?.Date ?? clock.GetUtcNow() + delay;
            throw new Miss(credit ? "insufficient quota" : $"HTTP {code}",
                credit || code is 401 or 402 or 403 or 408 or 429 or >= 500 ? until : null, info);
        }
        try
        {
            var doc = JsonNode.Parse(raw) ?? throw new JsonException();
            return parse(doc) with { Limits = info };
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentOutOfRangeException or FormatException)
        { throw new Miss("unexpected response", null, info); }
    }
}
