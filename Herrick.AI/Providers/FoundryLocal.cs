using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// Foundry Local's OpenAI-compatible server on this machine. Without an endpoint, the foundry CLI finds the server.
/// Typed requests send the schema as an instruction, and the client validates the answer.
/// </summary>
internal sealed class FoundryLocalServer(Route route) : LocalServer(route)
{
    public override async Task<Reply> SendAsync(Call call, CancellationToken ct)
    {
        string server;
        if (Endpoint is { } endpoint)
            server = Server(endpoint) ?? throw new Miss("Foundry Local endpoint not on this machine");
        else
        {
            var (status, _) = await call.RunAsync(CliPath ?? "foundry", ["server", "status", "-o", "json"], "", ct);
            server = (JsonNode.Parse(status)?["webUrls"] as JsonArray)?.FirstOrDefault()?.ToString() is { Length: > 0 } url
                ? Server(url) ?? throw new Miss("Foundry Local server is not on this machine")
                : throw new Miss("Foundry Local server unavailable");
        }

        var system = string.Join("\n\n", new[] { call.Prompt.Instructions,
            call.Prompt.Schema == null ? null : Call.SchemaInstruction + " " + call.Prompt.Schema }.OfType<string>());
        var content = call.Prompt.HasImages
            ? (object)await call.PartsAsync(ChatCompletions.TextPart, ChatCompletions.ImagePart, ct)
            : string.Join("\n", call.Prompt.Parts.Select(p => p.Value));
        return await call.PostAsync(server + "/v1/chat/completions",
            new { model = Model, messages = ChatCompletions.Messages(system.Length > 0 ? system : null, content),
                stream = call.Streams, max_tokens = call.MaxOutputTokens },
            doc => ChatCompletions.Parse(doc, Model), call.Streams ? new ChatCompletions.Chunks() : null, ct);
    }
}
