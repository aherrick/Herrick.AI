using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Herrick.AI;

/// <summary>A native batch API: submit many requests as one job, then check on it and read its results later.</summary>
internal interface IBatchApi
{
    /// <summary>The API's base URL; job paths are relative to it.</summary>
    string BatchRoot { get; }
    Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests, CancellationToken ct);
    Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct);
    BatchStatus BatchStatus(JsonNode job);
    Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job, CancellationToken ct);
}

internal sealed record BatchReply(string Id, JsonNode? Body, string? Error);

/// <summary>The provider definitely refused the job, so trying the next batch API cannot double-charge.</summary>
internal sealed class BatchRejected(int status, DateTimeOffset? retryAt)
    : HttpRequestException($"HTTP {status}", null, (System.Net.HttpStatusCode)status)
{
    public DateTimeOffset? RetryAt { get; } = retryAt;
}

/// <summary>
/// HTTP for one batch API. While a call creates a job, any failure whose outcome is uncertain becomes a
/// <see cref="BatchSubmissionException"/>, so the caller never resubmits work that may already be running.
/// </summary>
internal sealed class BatchCall(HttpClient http, string provider, string root, (string Name, string Value)[] headers,
    TimeProvider clock)
{
    public const int MaxBytes = 16 * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public string? InputFileId { get; set; }

    public static byte[] Bytes(object body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        if (bytes.Length > MaxBytes) throw new ArgumentException("V1 batches are limited to 16 MiB of encoded input.");
        return bytes;
    }

    public string SubmittedId(JsonNode doc, string property) => doc[property]?.ToString() is { Length: > 0 } id ? id
        : throw new BatchSubmissionException(provider, InputFileId, new JsonException("Missing batch job ID."));

    public Task<JsonNode> GetAsync(string path, CancellationToken ct) =>
        JsonAsync(HttpMethod.Get, path, null, false, ct);

    public Task<JsonNode> PostAsync(string path, object body, CancellationToken ct) =>
        JsonAsync(HttpMethod.Post, path, new ByteArrayContent(Bytes(body))
            { Headers = { ContentType = new("application/json") } }, true, ct);

    public async Task<JsonNode> JsonAsync(HttpMethod method, string path, HttpContent? content, bool createsJob,
        CancellationToken ct)
    {
        using var response = await SendAsync(method, path, content, createsJob, ct);
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))
                ?? throw new JsonException("Missing batch response.");
        }
        catch (Exception error) when (createsJob && error is not BatchSubmissionException)
        {
            throw new BatchSubmissionException(provider, InputFileId, error);
        }
    }

    public async Task<IReadOnlyList<JsonNode>> LinesAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, false, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var lines = new List<JsonNode>();
        while (await reader.ReadLineAsync(ct) is { } line)
            if (!string.IsNullOrWhiteSpace(line)) lines.Add(JsonNode.Parse(line) ?? throw new JsonException("Missing result."));
        return lines;
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, bool createsJob,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, root + path) { Content = content };
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        try
        {
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return response;
            var code = (int)response.StatusCode;
            var retry = response.Headers.RetryAfter;
            var until = retry?.Date ?? (retry?.Delta is { } delay ? clock.GetUtcNow() + delay : (DateTimeOffset?)null);
            response.Dispose();
            if (code is 400 or 401 or 402 or 403 or 404 or 413 or 422 or 429) throw new BatchRejected(code, until);
            throw new HttpRequestException($"Batch HTTP {code}");
        }
        catch (BatchRejected) { throw; }
        catch (Exception error) when (createsJob && error is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new BatchSubmissionException(provider, InputFileId, error);
        }
    }
}
