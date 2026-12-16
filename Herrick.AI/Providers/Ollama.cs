using System.Text;
using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// Ollama on this machine, at http://localhost:11434 unless an endpoint is set. Cloud models, whose names end in
/// -cloud or :cloud, are refused so that prompts stay local. A model that isn't installed fails, so the next
/// connection is tried.
/// </summary>
internal sealed class OllamaServer(Route route) : LocalServer(route)
{
    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        var server = Server(Endpoint ?? "http://localhost:11434") ?? throw new Miss("Ollama endpoint not on this machine");
        if (Model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) ||
            Model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase))
            throw new Miss("Ollama cloud model disabled");

        var text = new List<string>();
        var images = new List<string>();
        foreach (var part in call.Prompt.Parts)
        {
            if (part.ImagePath is not { } file)
            {
                text.Add(part.Value!);
                continue;
            }
            images.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(file, ct)));
            text.Add($"[Attached image {images.Count}]");
        }
        var user = new { role = "user", content = string.Join("\n", text), images = images.Count == 0 ? null : images };
        var body = new
        {
            model = Model, stream = call.Streams, format = call.Schema,
            messages = call.Prompt.Instructions is { } system
                ? new object[] { new { role = "system", content = system }, user }
                : [user],
            options = new { num_predict = call.MaxOutputTokens }
        };
        return await call.PostAsync(server + "/api/chat", body, doc =>
        {
            // A reply cut off at the token limit is incomplete.
            var answer = (bool?)doc["done"] == true && (string?)doc["done_reason"] != "length"
                ? (string?)doc["message"]?["content"] : null;
            return new(answer ?? "", (string?)doc["model"] ?? Model,
                new(doc["prompt_eval_count"].Long(), doc["eval_count"].Long()));
        }, call.Streams ? new Lines() : null, ct);
    }

    /// <summary>A streamed reply: a line for each piece of its text, and a last line with its finish and counts.</summary>
    sealed class Lines : Streamed
    {
        readonly StringBuilder text = new();
        JsonObject? last;

        public override void Read(JsonNode e, Call call)
        {
            if (e["error"] != null) throw new Miss("stream error", call.Later);
            if ((string?)e["message"]?["content"] is { } piece)
            {
                text.Append(piece);
                call.Write(piece);
            }
            last = e as JsonObject;
        }

        public override JsonNode? Whole
        {
            get
            {
                if (last != null) last["message"] = new JsonObject { ["content"] = text.ToString() };
                return last;
            }
        }
    }
}
