using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed partial class ClaudeProvider : IBatchProvider
{
    public async Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests, CancellationToken ct)
    {
        var job = await call.PostAsync("messages/batches", new
            { requests = requests.Select(r => new { custom_id = r.Id, @params = r.Body }) }, ct);
        return call.SubmittedId(job, "id");
    }

    public Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct) =>
        call.GetAsync("messages/batches/" + Uri.EscapeDataString(id), ct);

    public BatchStatus BatchStatus(JsonNode job)
    {
        var state = job["processing_status"]?.ToString() ?? "unknown";
        return new(state, state == "ended");
    }

    public async Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job, CancellationToken ct)
    {
        var id = job["id"]?.ToString() ?? throw new JsonException("Missing batch ID.");
        var rows = await call.LinesAsync("messages/batches/" + Uri.EscapeDataString(id) + "/results", ct);
        return rows.Select(row =>
        {
            var key = row["custom_id"]?.ToString() ?? throw new JsonException("Missing result ID.");
            var result = row["result"];
            return result?["type"]?.ToString() == "succeeded" && result["message"] != null
                ? new BatchReply(key, result["message"], null)
                : new BatchReply(key, null, result?["error"]?["error"]?["type"]?.ToString() ??
                    result?["type"]?.ToString() ?? "unknown error");
        }).ToArray();
    }
}
