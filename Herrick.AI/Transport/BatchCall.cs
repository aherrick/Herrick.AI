using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI;

/// <summary>
/// An API's batch service, which answers for half the price of asking the API, but can take hours. With batch on, each
/// request goes to it as a batch of one, and the attempt waits for the answer.
/// </summary>
internal interface IBatchApi
{
    /// <summary>The API's base URL, which a batch call's paths are relative to.</summary>
    string BatchRoot { get; }
    /// <summary>Submits a batch of one request, and returns the batch's ID.</summary>
    Task<string> SubmitAsync(BatchCall batch, object request, CancellationToken ct);
    /// <summary>The batch, once it has ended, or null while it runs.</summary>
    Task<JsonNode?> EndedAsync(BatchCall batch, string id, CancellationToken ct);
    /// <summary>The request's answer, from a batch that has ended. A request that failed is a miss.</summary>
    Task<JsonNode> AnswerAsync(BatchCall batch, string id, JsonNode ended, CancellationToken ct);
}

/// <summary>
/// One request as a batch of one: submitted, checked on every minute until it ends, and its answer read. A failure
/// is a miss, as it is for the API.
/// </summary>
internal sealed class BatchCall(Call call, string root, (string Name, string Value)[] headers)
{
    /// <summary>
    /// How long to wait for a batch. Claude's and OpenAI's batch services end a batch they couldn't finish in a day,
    /// and Gemini's in two, so this only stops waiting for one that never says it ended.
    /// </summary>
    public static readonly TimeSpan Wait = TimeSpan.FromDays(3);
    static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>Sends a request to the API's batch service, and waits for its answer.</summary>
    public static async Task<JsonNode> AnswerAsync(Call call, IBatchApi api, object request,
        (string Name, string Value)[] headers, CancellationToken ct)
    {
        var batch = new BatchCall(call, api.BatchRoot, headers);
        var id = await api.SubmitAsync(batch, request, ct);
        while (true)
        {
            // The batch is paid for, and checking on it is free, so a check that fails for a reason that can pass,
            // such as a dropped connection or a busy service, is tried again a minute later.
            try
            {
                if (await api.EndedAsync(batch, id, ct) is { } ended) return await api.AnswerAsync(batch, id, ended, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or
                OperationCanceledException or Miss { RetryAt: not null }) { }
            await Task.Delay(CheckEvery, call.Clock, ct);
        }
    }

    public async Task<JsonNode> GetAsync(string path, CancellationToken ct) =>
        Json(await call.RequestAsync(HttpMethod.Get, root + path, null, ct, headers));

    public Task<JsonNode> PostAsync(string path, object body, CancellationToken ct) =>
        PostAsync(path, JsonContent.Create(body, options: Call.Wire), ct);

    public async Task<JsonNode> PostAsync(string path, HttpContent content, CancellationToken ct) =>
        Json(await call.RequestAsync(HttpMethod.Post, root + path, content, ct, headers));

    /// <summary>A file of JSON lines, such as a batch's results.</summary>
    public async Task<IEnumerable<JsonNode>> LinesAsync(string path, CancellationToken ct) =>
        Call.JsonLines(await call.RequestAsync(HttpMethod.Get, root + path, null, ct, headers));

    static JsonNode Json(string text) => JsonNode.Parse(text) ?? throw new JsonException("Empty response.");

    /// <summary>The ID a new batch or file was given, in the property its API names it with.</summary>
    public static string Id(JsonNode created, string property) =>
        (string?)created[property] is { Length: > 0 } id ? id : throw new JsonException("Missing batch ID.");

    /// <summary>Why a request in a batch has no answer, in the batch service's own words.</summary>
    public static Miss Failed(string kind, string? reason = null) =>
        new(string.IsNullOrWhiteSpace(reason) ? "batch " + kind : $"batch {kind}: {Call.OneLine(reason)}");
}
