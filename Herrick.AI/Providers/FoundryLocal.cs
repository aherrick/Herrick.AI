using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// Foundry Local's OpenAI-compatible server on this machine. Without an endpoint, the foundry CLI finds the server and
/// its loaded models. Typed requests send the schema as an instruction, and the client validates the answer.
/// </summary>
internal sealed class FoundryLocalServer(Route route) : LocalServer(route)
{
    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        var images = call.Prompt.HasImages;
        var model = Model;
        string server;
        if (Route.Endpoint is { } endpoint)
        {
            server = Server(endpoint)!;
            if (model == "auto")
            {
                var loaded = await call.GetJsonAsync(server + "/openai/loadedmodels", ct);
                if (loaded is not JsonArray models || models.FirstOrDefault() is not JsonValue id ||
                    !id.TryGetValue<string>(out model) || string.IsNullOrWhiteSpace(model))
                    throw new Miss("no loaded Foundry Local model");
            }
        }
        else
        {
            var exe = Route.CliPath ?? "foundry";
            var (status, _) = await call.RunAsync(exe, ["server", "status", "-o", "json"], "", ct);
            server = (JsonNode.Parse(status)?["webUrls"] as JsonArray)?.FirstOrDefault()?.ToString() is { Length: > 0 } url
                ? Server(url) ?? throw new Miss("Foundry Local server is not on this machine")
                : throw new Miss("Foundry Local server unavailable");
            if (model == "auto")
            {
                // /v1/models also lists catalog entries that were never downloaded, so ask the CLI what is loaded.
                var (loaded, _) = await call.RunAsync(exe, ["model", "list", "--loaded", "-o", "json"], "", ct);
                model = (JsonNode.Parse(loaded)?["models"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(m =>
                    m["type"]?.ToString() == "Multimodal" || !images && m["type"]?.ToString() == "Chat")?["id"]?.ToString();
                if (string.IsNullOrWhiteSpace(model))
                    throw new Miss(images ? "no loaded Foundry Local vision model" : "no loaded Foundry Local chat model");
            }
        }

        var system = string.Join("\n\n", new[] { call.Prompt.Instructions,
            call.Prompt.Schema == null ? null : Call.SchemaInstruction + " " + call.Prompt.Schema }.OfType<string>());
        var content = images
            ? (object)await call.PartsAsync(ChatCompletions.TextPart, ChatCompletions.ImagePart, ct)
            : string.Join("\n", call.Prompt.Parts.Select(p => p.Value));
        return await call.PostAsync(server + "/v1/chat/completions",
            new { model, messages = ChatCompletions.Messages(system.Length > 0 ? system : null, content), stream = false,
                max_tokens = call.MaxOutputTokens },
            doc => ChatCompletions.Parse(doc, model), ct);
    }
}
