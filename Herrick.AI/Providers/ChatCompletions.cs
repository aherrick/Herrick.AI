using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal static class ChatCompletions
{
    public static Reply Parse(JsonNode doc, string model)
    {
        var choice = doc["choices"]?[0];
        var text = (string?)choice?["finish_reason"] == "stop" ? (string?)choice["message"]?["content"] : null;
        var u = doc["usage"];
        return new(text ?? "", (string?)doc["model"] ?? model, Usage: u == null ? null : new(
            (long?)u["prompt_tokens"], (long?)u["completion_tokens"], (long?)u["prompt_tokens_details"]?["cached_tokens"]));
    }
}
