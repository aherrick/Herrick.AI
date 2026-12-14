using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// Ollama on this machine, at http://localhost:11434 unless an endpoint is set. "auto" picks the first installed
/// model. Cloud models, whose names end in -cloud or :cloud, are refused so that prompts stay local.
/// </summary>
internal sealed class OllamaServer(Route route) : LocalServer(route)
{
    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        var server = Server(Route.Endpoint ?? "http://localhost:11434")!;
        var model = Model;
        if (model == "auto")
        {
            var tags = await call.GetJsonAsync(server + "/api/tags", ct);
            model = ((tags as JsonObject)?["models"] as JsonArray)?.OfType<JsonObject>()
                .Where(m => m["remote_model"] == null && m["remote_host"] == null)
                .Select(m => m["name"]?.ToString()).FirstOrDefault(IsLocal)
                ?? throw new Miss("no installed Ollama model");
        }
        if (!IsLocal(model)) throw new Miss("Ollama cloud model disabled");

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
            model, stream = false, format = call.Schema,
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
            return new(answer ?? "", (string?)doc["model"] ?? model,
                new(doc["prompt_eval_count"].Long(), doc["eval_count"].Long()));
        }, ct);
    }

    static bool IsLocal(string? name) => !string.IsNullOrWhiteSpace(name) &&
        !name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) &&
        !name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase);
}
