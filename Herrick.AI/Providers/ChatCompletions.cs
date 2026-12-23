using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// A cloud API that speaks chat completions with a key: Azure Foundry, and any other OpenAI-compatible API. Each says
/// where it is and how it takes the key.
/// </summary>
internal abstract class ChatCompletionsApi(Route route) : ApiProvider(route)
{
    // The key goes with the request, so only an HTTPS endpoint will do, and one with nothing in it but its address.
    protected Uri? HttpsEndpoint => Uri.TryCreate(Endpoint?.Trim(), UriKind.Absolute, out var root) &&
        root is { Scheme: "https", Query: "", Fragment: "", UserInfo: "" } ? root : null;

    public override async Task<object> BodyAsync(Call call, CancellationToken ct)
    {
        var content = await call.Prompt.PartsAsync(ChatCompletions.TextPart, ChatCompletions.ImagePart, ct);
        return new
        {
            model = Model,
            messages = ChatCompletions.Messages(call.Prompt.Instructions, content),
            reasoning_effort = Effort,
            response_format = ChatCompletions.ResponseFormat(call.Schema),
            stream = call.Streams ? true : (bool?)null,
            stream_options = call.Streams ? new { include_usage = true } : null
        };
    }

    public override Reply Parse(JsonNode doc) => ChatCompletions.Parse(doc, Model);
    protected override Streamed NewStream() => new ChatCompletions.Chunks();
}

/// <summary>The chat completions protocol, shared by Azure Foundry, OpenAI-compatible APIs and Foundry Local.</summary>
internal static class ChatCompletions
{
    /// <summary>
    /// A streamed completion: its text arrives in chunks, the finish reason with the last one, and the counts, when
    /// asked for, in a chunk of their own.
    /// </summary>
    public sealed class Chunks : Streamed
    {
        string? model, finish;
        JsonNode? usage;

        public override void Read(JsonNode e, Call call)
        {
            if (e["error"] != null) throw new Miss("stream error", call.Later);
            model ??= (string?)e["model"] is { Length: > 0 } name ? name : null;
            usage = e["usage"] ?? usage;
            if ((e["choices"] as JsonArray)?.FirstOrDefault() is not { } choice) return;
            if ((string?)choice["delta"]?["content"] is { } piece) Add(piece, call);
            finish = (string?)choice["finish_reason"] ?? finish;
        }

        public override JsonNode? Whole => new JsonObject
        {
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["finish_reason"] = finish, ["message"] = new JsonObject { ["content"] = Text.ToString() }
            }),
            ["usage"] = usage?.DeepClone()
        };
    }

    public static object TextPart(string text) => new { type = "text", text };
    public static object ImagePart(Call.Image image) => new { type = "image_url", image_url = new { url = image.Url } };

    /// <summary>What asks for JSON that matches a schema, or null without one.</summary>
    public static object? ResponseFormat(JsonNode? schema) => schema == null ? null : new
    {
        type = "json_schema", json_schema = new { name = "answer", strict = true, schema }
    };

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
