using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed class OllamaProvider(Route route) : LocalServerProvider(route)
{
    public override async Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct)
    {
        var server = Server(Route.Endpoint ?? "http://localhost:11434");
        var model = Route.Model;
        if (model == "auto")
        {
            var tags = await api.GetAsync(server + "/api/tags", ct);
            var models = (tags as JsonObject)?["models"] as JsonArray;
            model = models?.OfType<JsonObject>()
                .Where(m => m["remote_model"] == null && m["remote_host"] == null)
                .Select(m => m["name"]?.ToString()).FirstOrDefault(IsLocal)
                ?? throw new Miss("no installed Ollama model");
        }
        if (!IsLocal(model)) throw new Miss("Ollama cloud model disabled");

        var messages = new List<object>();
        if (api.Instructions != null) messages.Add(new { role = "system", content = api.Instructions });
        var text = new List<string>();
        var images = new List<string>();
        foreach (var part in api.Request.Parts)
        {
            if (part.ImagePath is { } file)
            {
                images.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(file, ct)));
                text.Add($"[Attached image {images.Count}]");
            }
            else text.Add(part.Text!);
        }
        messages.Add(new { role = "user", content = string.Join("\n", text), images = images.Count == 0 ? null : images });
        var body = new { model, messages, stream = false, format = api.Request.JsonOnly ? (object)"json" : api.Schema,
            options = new { num_predict = api.MaxOutputTokens } };
        return await api.PostAsync(server + "/api/chat", body, doc =>
        {
            string? answer = (bool?)doc["done"] == true && (string?)doc["done_reason"] != "length"
                ? (string?)doc["message"]?["content"] : null;
            return new(answer ?? "", (string?)doc["model"] ?? model,
                Usage: new((long?)doc["prompt_eval_count"], (long?)doc["eval_count"]));
        }, ct);
    }

    static bool IsLocal(string? name) => !string.IsNullOrWhiteSpace(name) &&
        !name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) &&
        !name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase);
}
