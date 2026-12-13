using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

// OpenAI and Grok use the same Responses protocol.
internal abstract class ResponsesProvider(Route route, string endpoint) : Provider(route)
{
    public override async Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct)
    {
        var content = await api.PartsAsync(
            text => new { type = "input_text", text },
            image => new { type = "input_image", image_url = image.Url }, ct);
        var schema = api.Schema;
        var body = new
        {
            model = Route.Model,
            instructions = api.Instructions,
            store = false,
            max_output_tokens = api.MaxOutputTokens,
            input = new[] { new { role = "user", content } },
            reasoning = Effort == null ? null : new { effort = Effort },
            text = api.Request.JsonOnly ? (object)new { format = new { type = "json_object" } } : schema == null ? null : new
            {
                format = new { type = "json_schema", name = "answer", strict = true, schema }
            }
        };
        return await api.PostAsync(endpoint, body, Parse, ct, ("Authorization", "Bearer " + api.Key));
    }

    static Reply Parse(JsonNode doc)
    {
        var text = (string?)doc["status"] == "completed"
            ? string.Concat(doc["output"]?.AsArray()
                .Where(n => (string?)n?["type"] == "message")
                .Select(n => ApiCall.Text(n?["content"])) ?? [])
            : "";
        var u = doc["usage"];
        return new(text, (string?)doc["model"], Usage: u == null ? null : new(
            (long?)u["input_tokens"], (long?)u["output_tokens"], (long?)u["input_tokens_details"]?["cached_tokens"],
            CostUsd: u["cost_in_usd_ticks"] is JsonValue cost && cost.TryGetValue<decimal>(out var ticks)
                ? ticks / 10_000_000_000m : null));
    }
}
