using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>The chat completions protocol, shared by Azure Foundry and Foundry Local.</summary>
internal static class ChatCompletions
{
    public static object TextPart(string text) => new { type = "text", text };
    public static object ImagePart(Call.Image image) => new { type = "image_url", image_url = new { url = image.Url } };

    /// <summary>The system message, when there are instructions, then the user's content.</summary>
    public static object[] Messages(string? system, object content) => system == null
        ? [new { role = "user", content }]
        : [new { role = "system", content = system }, new { role = "user", content }];

    public static Reply Parse(JsonNode doc, string model)
    {
        var choice = doc["choices"]?[0];
        // Anything but a natural stop, such as a length cut-off, is incomplete.
        var text = (string?)choice?["finish_reason"] == "stop" ? (string?)choice["message"]?["content"] : null;
        var u = doc["usage"];
        return new(text ?? "", (string?)doc["model"] ?? model, u == null ? null : new(
            u["prompt_tokens"].Long(), u["completion_tokens"].Long(), u["prompt_tokens_details"]?["cached_tokens"].Long()));
    }
}
