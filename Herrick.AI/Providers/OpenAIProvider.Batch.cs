using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed partial class OpenAIProvider : IBatchProvider
{
    public async Task<string> SubmitBatchAsync(BatchCall call, IReadOnlyList<(string Id, object Body)> requests, CancellationToken ct)
    {
        var jsonl = string.Join("\n", requests.Select(r => JsonSerializer.Serialize(new
            { custom_id = r.Id, method = "POST", url = "/v1/responses", body = r.Body }, BatchCall.Json))) + "\n";
        var bytes = Encoding.UTF8.GetBytes(jsonl);
        if (bytes.Length > BatchCall.MaxBytes) throw new ArgumentException("V1 batch input exceeds 16 MiB.");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("batch"), "purpose");
        form.Add(new ByteArrayContent(bytes), "file", "requests.jsonl");
        var upload = await call.JsonAsync(HttpMethod.Post, "files", form, false, ct);
        call.InputFileId = upload["id"]?.ToString() ?? throw new JsonException("Missing batch input file ID.");
        var job = await call.PostAsync("batches", new
            { input_file_id = call.InputFileId, endpoint = "/v1/responses", completion_window = "24h" }, ct);
        return call.SubmittedId(job, "id");
    }

    public Task<JsonNode> ReadBatchAsync(BatchCall call, string id, CancellationToken ct) =>
        call.GetAsync("batches/" + Uri.EscapeDataString(id), ct);

    public BatchStatus BatchStatus(JsonNode job)
    {
        var state = job["status"]?.ToString() ?? "unknown";
        return new(state, state is "completed" or "failed" or "expired" or "cancelled");
    }

    public async Task<IReadOnlyList<BatchReply>> ReadBatchResultsAsync(BatchCall call, BatchJob handle, JsonNode job, CancellationToken ct)
    {
        var replies = new List<BatchReply>();
        foreach (var field in new[] { "output_file_id", "error_file_id" })
        {
            if (job[field]?.ToString() is not { Length: > 0 } file) continue;
            foreach (var row in await call.LinesAsync("files/" + Uri.EscapeDataString(file) + "/content", ct))
            {
                var id = row["custom_id"]?.ToString() ?? throw new JsonException("Missing batch result ID.");
                var response = row["response"];
                var code = (int?)response?["status_code"];
                replies.Add(code is >= 200 and < 300 && response?["body"] != null
                    ? new(id, response["body"], null)
                    : new(id, null, row["error"]?["code"]?.ToString() ?? $"HTTP {code?.ToString() ?? "unknown"}"));
            }
        }
        return replies;
    }
}
