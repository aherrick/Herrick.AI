using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Herrick.AI;

/// <summary>
/// Sends a prompt to a CLI over ACP, which carries image data through stdin and so avoids command-line size limits.
/// Each call starts a fresh process and session. The CLI may read only staged copies of our own attachments; every
/// other request it makes is declined.
/// </summary>
internal static class Acp
{
    /// <param name="Exe">The CLI.</param>
    /// <param name="Args">Its arguments for ACP mode.</param>
    /// <param name="Model">The model to select.</param>
    /// <param name="ThoughtLevel">Reasoning effort, set through the session's thought_level option.</param>
    /// <param name="AttachmentCache">Another folder where the CLI stages attachments, if it uses one.</param>
    /// <param name="Streams">
    /// The CLI has no tools, so everything it says is the answer, and its text can be passed on as it arrives. A CLI
    /// with tools may comment before using one, which is left out of the answer.
    /// </param>
    /// <param name="Environment">Variables to set for the CLI.</param>
    public sealed record Options(string Exe, IReadOnlyList<string> Args, string Model,
        string? ThoughtLevel = null, string? AttachmentCache = null, bool Streams = false,
        IReadOnlyDictionary<string, string>? Environment = null);

    public static async Task<Reply> QueryAsync(Call call, Options options, CancellationToken ct)
    {
        // ACP has no system prompt, so instructions come first.
        var prompt = new List<object>();
        if (call.Prompt.Instructions is { } instructions) prompt.Add(new { type = "text", text = instructions });
        var attachments = new HashSet<string>();
        foreach (var part in call.Prompt.Parts)
        {
            if (part.ImagePath is not { } path)
            {
                prompt.Add(new { type = "text", text = part.Value });
                continue;
            }
            var bytes = await File.ReadAllBytesAsync(path, ct);
            attachments.Add(Convert.ToHexString(SHA256.HashData(bytes)));
            prompt.Add(new { type = "image", mimeType = Call.Mime(path), data = Convert.ToBase64String(bytes) });
        }
        if (call.Prompt.Schema != null)
            prompt.Add(new { type = "text", text = Call.SchemaInstruction + " " + call.Prompt.Schema });

        await using var session = new StdioSession(call.Start(options.Exe, options.Args, options.Environment), "ACP",
            call.Later);
        var text = new StringBuilder();

        async Task<JsonNode> Ask(int id, string method, object parameters)
        {
            await session.SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, ct);
            return await session.ReceiveAsync(id, ct, Handle);
        }

        // Collects the streamed answer and answers the CLI's own requests.
        async Task Handle(JsonNode message)
        {
            if (message["method"]?.ToString() == "session/update")
            {
                var update = message["params"]?["update"];
                var kind = update?["sessionUpdate"]?.ToString();
                if (kind == "agent_message_chunk" && update?["content"]?["type"]?.ToString() == "text")
                {
                    var piece = update["content"]?["text"]?.ToString() ?? "";
                    text.Append(piece);
                    if (options.Streams) call.Write(piece);
                }
                // Text before a tool call is commentary, not the answer.
                if (kind == "tool_call") text.Clear();
                return;
            }
            if (message["method"] is not { } method || message["id"] == null) return;
            if (method.ToString() == "session/request_permission")
            {
                var option = await AttachmentRead(message["params"]);
                await session.SendAsync(new { jsonrpc = "2.0", id = message["id"], result = new
                {
                    outcome = option == null ? (object)new { outcome = "cancelled" } : new { outcome = "selected", optionId = option }
                } }, ct);
            }
            else await session.SendAsync(new { jsonrpc = "2.0", id = message["id"],
                error = new { code = -32601, message = "Client capability unavailable" } }, ct);
        }

        // Allows a read only of a staged copy of one of our images, matched by its hash.
        async Task<string?> AttachmentRead(JsonNode? parameters)
        {
            var tool = parameters?["toolCall"];
            if (tool?["kind"]?.ToString() != "read") return null;
            var path = tool["rawInput"]?["target_file"]?.ToString() ??
                (tool["locations"] as JsonArray)?.FirstOrDefault()?["path"]?.ToString();
            if (path == null || !Path.IsPathFullyQualified(path)) return null;
            path = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool Inside(string folder) =>
                path.StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);
            if (!Inside(call.Folder) && !(options.AttachmentCache is { } cache && Inside(cache)) || !File.Exists(path))
                return null;
            await using var file = File.OpenRead(path);
            if (!attachments.Contains(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)))) return null;
            return (parameters?["options"] as JsonArray)?.FirstOrDefault(o =>
                o?["kind"]?.ToString() == "allow_once")?["optionId"]?.ToString();
        }

        var init = await Ask(1, "initialize", new
        {
            protocolVersion = 1, clientCapabilities = new { }, clientInfo = new { name = "herrick-ai", version = "1.0.0" }
        });
        if (call.Prompt.HasImages && (bool?)init["agentCapabilities"]?["promptCapabilities"]?["image"] != true)
            throw new Miss("CLI image input unavailable");
        var created = await Ask(2, "session/new", new { cwd = call.Folder, mcpServers = Array.Empty<object>() });
        var sessionId = created["sessionId"]?.ToString() ?? throw new Miss("Missing ACP session");
        await Ask(3, "session/set_model", new { sessionId, modelId = options.Model });
        if (options.ThoughtLevel is { } level)
        {
            var option = (created["configOptions"] as JsonArray)?.FirstOrDefault(o =>
                o?["category"]?.ToString() == "thought_level");
            if (option?["id"]?.ToString() is not { } configId) throw new Miss("CLI reasoning effort unavailable");
            await Ask(4, "session/set_config_option", new { sessionId, configId, value = level });
        }
        var result = await Ask(5, "session/prompt", new { sessionId, prompt });
        var counts = result["usage"] ?? result["_meta"]?["usage"] ?? result["_meta"]?["antigravity"]?["turnUsage"];
        var usage = counts == null ? null : new Usage(
            counts["inputTokens"].Long() ?? counts["input_tokens"].Long(),
            counts["outputTokens"].Long() ?? counts["output_tokens"].Long(),
            counts["cachedReadTokens"].Long() ?? counts["cacheReadTokens"].Long(),
            ThinkingTokens: counts["reasoningTokens"].Long() ?? counts["thoughtTokens"].Long());
        if (result["stopReason"]?.ToString() != "end_turn")
            throw new Miss("Incomplete ACP response", call.Later, usage: usage);
        return new(text.ToString(), options.Model, usage);
    }
}
