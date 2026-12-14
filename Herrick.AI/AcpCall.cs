using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace Herrick.AI;

// ACP carries image data over stdin, avoiding Windows command-line size limits.
internal static class AcpCall
{
    public static async Task<Reply> QueryAsync(CliCall cli, Route route, CancellationToken ct)
    {
        var prompt = new List<object>();
        var imageHashes = new HashSet<string>();
        foreach (var part in cli.Request.Parts)
        {
            if (part.ImagePath is { } path)
            {
                var bytes = await File.ReadAllBytesAsync(path, ct);
                imageHashes.Add(Convert.ToHexString(SHA256.HashData(bytes)));
                prompt.Add(new { type = "image", mimeType = ApiCall.Mime(path), data = Convert.ToBase64String(bytes) });
            }
            else prompt.Add(new { type = "text", text = part.Text });
        }
        if (cli.Request.Schema != null)
            prompt.Add(new { type = "text", text = "Return only JSON matching this schema. " + cli.Request.Schema });

        List<string> args = route.Provider == "gemini" ? ["acp"] :
            ["--no-memory", "--tools", "read_file", "--deny", "Write(*)", "--deny", "Bash(*)", "--max-turns", "4"];
        if (route.Provider == "grok")
        {
            if (route.Effort != "default") args.AddRange(["--effort", route.Effort]);
            args.AddRange(["agent", "stdio"]);
        }
        using var process = cli.StartProcess(route.CliPath ?? (route.Provider == "gemini" ? "agy" : "grok"), args);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var text = new StringBuilder();
        JsonNode? turnUsage = null;
        try
        {
            async Task<string?> ImagePermission(JsonNode? parameters)
            {
                var call = parameters?["toolCall"];
                if (call?["kind"]?.ToString() != "read") return null;
                var path = call["rawInput"]?["target_file"]?.ToString() ??
                    call["locations"]?[0]?["path"]?.ToString();
                if (path == null || !Path.IsPathFullyQualified(path)) return null;
                path = Path.GetFullPath(path);
                var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".grok", "agent-host", "projects") + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!path.StartsWith(cli.DirectoryPath + Path.DirectorySeparatorChar, comparison) &&
                    !(route.Provider == "grok" && path.StartsWith(cache, comparison))) return null;
                if (!File.Exists(path)) return null;
                using var file = File.OpenRead(path);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
                if (!imageHashes.Contains(hash)) return null;
                return (parameters?["options"] as JsonArray)?.FirstOrDefault(o =>
                    o?["kind"]?.ToString() == "allow_once")?["optionId"]?.ToString();
            }

            async Task Send(object message)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
            }
            async Task<JsonNode> Receive(int id)
            {
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    var message = JsonNode.Parse(line);
                    if (message?["method"]?.ToString() == "session/update")
                    {
                        var update = message["params"]?["update"];
                        if (update?["sessionUpdate"]?.ToString() == "agent_message_chunk" &&
                            update["content"]?["type"]?.ToString() == "text")
                            text.Append(update["content"]?["text"]?.ToString());
                        if (update?["sessionUpdate"]?.ToString() == "tool_call") text.Clear();
                        continue;
                    }
                    if (message?["method"] != null && message["id"] != null)
                    {
                        if (message["method"]!.ToString() == "session/request_permission")
                        {
                            var option = await ImagePermission(message["params"]);
                            await Send(new { jsonrpc = "2.0", id = message["id"],
                                result = new { outcome = option == null ? (object)new { outcome = "cancelled" } :
                                    new { outcome = "selected", optionId = option } } });
                        }
                        else
                            await Send(new { jsonrpc = "2.0", id = message["id"],
                                error = new { code = -32601, message = "Client capability unavailable" } });
                        continue;
                    }
                    if (message?["id"]?.ToString() != id.ToString()) continue;
                    if (message["error"] != null) throw new Miss("ACP request failed", cli.Later);
                    return message["result"] ?? throw new Miss("Missing ACP result");
                }
                throw new Miss("ACP server disconnected", cli.Later);
            }
            await Send(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new
            {
                protocolVersion = 1, clientCapabilities = new { },
                clientInfo = new { name = "herrick-ai", version = "1.0.0" }
            } });
            var init = await Receive(1);
            if ((bool?)init["agentCapabilities"]?["promptCapabilities"]?["image"] != true)
                throw new Miss("CLI image input unavailable");
            await Send(new { jsonrpc = "2.0", id = 2, method = "session/new",
                @params = new { cwd = cli.DirectoryPath, mcpServers = Array.Empty<object>() } });
            var session = await Receive(2);
            var sessionId = session["sessionId"]?.ToString() ?? throw new Miss("Missing ACP session");
            await Send(new { jsonrpc = "2.0", id = 3, method = "session/set_model",
                @params = new { sessionId, modelId = route.Model } });
            await Receive(3);

            if (route.Provider == "gemini" && route.Effort != "default")
            {
                var option = (session["configOptions"] as JsonArray)?.FirstOrDefault(o =>
                    o?["category"]?.ToString() == "thought_level");
                if (option?["id"] == null) throw new Miss("CLI reasoning effort unavailable");
                await Send(new { jsonrpc = "2.0", id = 4, method = "session/set_config_option",
                    @params = new { sessionId, configId = option["id"]!.ToString(), value = route.Effort } });
                await Receive(4);
            }
            await Send(new { jsonrpc = "2.0", id = 5, method = "session/prompt", @params = new { sessionId, prompt } });
            var result = await Receive(5);
            turnUsage = result["usage"] ?? result["_meta"]?["usage"] ??
                result["_meta"]?["antigravity"]?["turnUsage"];
            long? Count(string name) => turnUsage?[name] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
            Usage? usage = turnUsage == null ? null :
                new(Count("inputTokens") ?? Count("input_tokens"), Count("outputTokens") ?? Count("output_tokens"),
                    Count("cachedReadTokens") ?? Count("cacheReadTokens"), ThinkingTokens: Count("reasoningTokens"));
            if (result["stopReason"]?.ToString() != "end_turn")
                throw new Miss("Incomplete ACP response", cli.Later, usage: usage);
            return new(text.ToString(), route.Model, Usage: usage);
        }
        finally
        {
            if (!process.HasExited) try { process.Kill(true); } catch (InvalidOperationException) { }
            try { await stderr; } catch (OperationCanceledException) { }
        }
    }
}
