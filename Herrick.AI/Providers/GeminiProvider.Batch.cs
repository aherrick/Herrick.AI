using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed partial class GeminiProvider : IBatchProvider
{
    public async Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests, CancellationToken ct)
    {
        var job = await call.PostAsync("models/" + Uri.EscapeDataString(Route.Model) + ":batchGenerateContent", new
        {
            batch = new
            {
                display_name = "Herrick.AI",
                input_config = new { requests = new { requests = requests.Select(r =>
                    new { request = r.Body, metadata = new { key = r.Id } }) } }
            }
        }, ct);
        return call.SubmittedId(job, "name");
    }

    public Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct) =>
        call.GetAsync("batches/" + Uri.EscapeDataString(id["batches/".Length..]), ct);

    public BatchStatus BatchStatus(JsonNode job)
    {
        var state = job["metadata"]?["state"]?.ToString() ?? job["state"]?.ToString() ?? "unknown";
        return new(state, (bool?)job["done"] == true ||
            state is "JOB_STATE_SUCCEEDED" or "JOB_STATE_FAILED" or "JOB_STATE_CANCELLED" or "JOB_STATE_EXPIRED" or
                "BATCH_STATE_SUCCEEDED" or "BATCH_STATE_FAILED" or "BATCH_STATE_CANCELLED" or "BATCH_STATE_EXPIRED");
    }

    public Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var inline = job["response"]?["inlinedResponses"] ?? job["output"]?["inlinedResponses"] ?? job["dest"]?["inlinedResponses"];
        var rows = inline as JsonArray ?? inline?["inlinedResponses"] as JsonArray;
        if (rows == null)
        {
            if (job["response"]?["responsesFile"] != null || job["dest"]?["fileName"] != null)
                throw new NotSupportedException("V1 Gemini batches support inline results only.");
            return Task.FromResult<IReadOnlyList<BatchReply>>([]);
        }
        if (rows.Count != handle.RequestIds.Count && rows.Any(row => row?["metadata"]?["key"] == null))
            throw new JsonException("Gemini returned an incomplete unkeyed result list.");
        var replies = rows.Select((row, index) =>
        {
            var id = row?["metadata"]?["key"]?.ToString() ?? handle.RequestIds[index];
            return row?["response"] != null ? new BatchReply(id, row["response"], null) :
                new BatchReply(id, null, row?["error"]?["status"]?.ToString() ??
                    row?["error"]?["code"]?.ToString() ?? "unknown error");
        }).ToArray();
        return Task.FromResult<IReadOnlyList<BatchReply>>(replies);
    }
}
