using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

internal sealed class FoundryLocalProvider(Route route) : LocalServerProvider(route)
{
    public override async Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct)
    {
        var hasImages = api.Request.Parts.Any(p => p.ImagePath != null);
        var model = Route.Model;
        string server;
        if (Route.Endpoint == null)
        {
            using var cli = api.CreateCli();
            var exe = Route.CliPath ?? "foundry";
            var status = await cli.RunAsync(exe, ["server", "status", "-o", "json"], "", ct);
            if (JsonNode.Parse(status.Out)?["webUrls"] is not JsonArray urls ||
                urls.FirstOrDefault()?.ToString() is not { Length: > 0 } endpoint)
                throw new Miss("Foundry Local server unavailable");
            server = Server(endpoint);

            if (model == "auto")
            {
                // /v1/models includes catalog entries that have never been downloaded.
                var loaded = await cli.RunAsync(exe, ["model", "list", "--loaded", "-o", "json"], "", ct);
                var models = JsonNode.Parse(loaded.Out)?["models"] as JsonArray;
                var match = models?.OfType<JsonObject>().FirstOrDefault(m =>
                    m["type"]?.ToString() == "Multimodal" || !hasImages && m["type"]?.ToString() == "Chat");
                model = match?["id"]?.ToString();
                if (string.IsNullOrWhiteSpace(model))
                    throw new Miss(hasImages ? "no loaded Foundry Local vision model" : "no loaded Foundry Local chat model");
            }
        }
        else
        {
            server = Server(Route.Endpoint);
            if (model == "auto")
            {
                var loaded = await api.GetAsync(server + "/openai/loadedmodels", ct);
                if (loaded is not JsonArray models || models.FirstOrDefault() is not JsonValue id ||
                    !id.TryGetValue<string>(out model) || string.IsNullOrWhiteSpace(model))
                    throw new Miss("no loaded Foundry Local model");
            }
        }

        var messages = new List<object>();
        if (api.Instructions != null) messages.Add(new { role = "system", content = api.Instructions });
        if (api.Schema != null) messages.Add(new { role = "system", content = $"Return only JSON matching {api.Schema}" });
        if (!hasImages)
            messages.Add(new { role = "user", content = string.Join("\n", api.Request.Parts.Select(p => p.Text)) });
        else
        {
            var content = await api.PartsAsync(text => new { type = "text", text },
                image => new { type = "image_url", image_url = new { url = image.Url } }, ct);
            messages.Add(new { role = "user", content });
        }
        return await api.PostAsync(server + "/v1/chat/completions",
            new { model, messages, stream = false, max_tokens = api.MaxOutputTokens },
            doc => ChatCompletions.Parse(doc, model), ct);
    }
}
