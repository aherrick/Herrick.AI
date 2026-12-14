using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Herrick.AI;

internal interface IBatchProvider
{
    Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests, CancellationToken ct);
    Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct);
    BatchStatus BatchStatus(JsonNode job);
    Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job, CancellationToken ct);
}

internal sealed record BatchReply(string Id, JsonNode? Body, string? Error);
internal sealed class BatchRejected(int status, DateTimeOffset? retryAt)
    : HttpRequestException($"HTTP {status}", null, (System.Net.HttpStatusCode)status)
{
    public DateTimeOffset? RetryAt { get; } = retryAt;
}

internal sealed class BatchCall(HttpClient http, Route route, string key, TimeProvider clock)
{
    public const int MaxBytes = 16 * 1024 * 1024;
    public string? InputFileId { get; set; }
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    string Root => route.Provider switch
    {
        "openai" => "https://api.openai.com/v1/",
        "claude" => "https://api.anthropic.com/v1/",
        "gemini" => "https://generativelanguage.googleapis.com/v1beta/",
        _ => throw new NotSupportedException("Native batch processing is unavailable.")
    };

    public static byte[] Bytes(object body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        if (bytes.Length > MaxBytes) throw new ArgumentException("V1 batches are limited to 16 MiB of encoded input.");
        return bytes;
    }

    public string SubmittedId(JsonNode doc, string property)
    {
        if (doc[property]?.ToString() is { Length: > 0 } id) return id;
        throw new BatchSubmissionException(route.Provider, InputFileId, new JsonException("Missing batch job ID."));
    }

    public Task<JsonNode> GetAsync(string path, CancellationToken ct) =>
        JsonAsync(HttpMethod.Get, path, null, false, ct);
    public Task<JsonNode> PostAsync(string path, object body, CancellationToken ct) =>
        JsonAsync(HttpMethod.Post, path, new ByteArrayContent(Bytes(body))
            { Headers = { ContentType = new("application/json") } }, true, ct);

    public async Task<JsonNode> JsonAsync(HttpMethod method, string path, HttpContent? content,
        bool createsJob, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, content, createsJob, ct);
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))
                ?? throw new JsonException("Missing batch response.");
        }
        catch (Exception error) when (createsJob && error is not BatchSubmissionException)
        {
            throw new BatchSubmissionException(route.Provider, InputFileId, error);
        }
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        bool createsJob, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, Root + path) { Content = content };
        if (route.Provider == "openai") request.Headers.Add("Authorization", "Bearer " + key);
        else if (route.Provider == "claude")
        {
            request.Headers.Add("x-api-key", key);
            request.Headers.Add("anthropic-version", "2023-06-01");
        }
        else request.Headers.Add("x-goog-api-key", key);
        try
        {
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return response;
            var code = (int)response.StatusCode;
            var retry = response.Headers.RetryAfter;
            var until = retry?.Date ?? (retry?.Delta is { } delay ? clock.GetUtcNow() + delay : (DateTimeOffset?)null);
            response.Dispose();
            if (code is 400 or 401 or 402 or 403 or 404 or 413 or 422 or 429)
                throw new BatchRejected(code, until);
            throw new HttpRequestException($"Batch HTTP {code}");
        }
        catch (BatchRejected) { throw; }
        catch (Exception error) when (createsJob && error is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new BatchSubmissionException(route.Provider, InputFileId, error);
        }
    }

    public async Task<IReadOnlyList<JsonNode>> LinesAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, false, ct);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var lines = new List<JsonNode>();
        while (await reader.ReadLineAsync(ct) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) lines.Add(JsonNode.Parse(line) ?? throw new JsonException("Missing result."));
        return lines;
    }
}
