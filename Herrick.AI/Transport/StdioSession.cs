using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.AI;

/// <summary>JSON messages, one per line, over a CLI's stdin and stdout, as ACP and the Codex app server use.</summary>
internal sealed class StdioSession(Process process, string name, DateTimeOffset retryAt) : IAsyncDisposable
{
    // Drain stderr so a chatty CLI cannot stall on a full pipe.
    readonly Task<string> stderr = process.StandardError.ReadToEndAsync();

    public async Task SendAsync(object message, CancellationToken ct)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
    }

    /// <summary>Reads until the response to <paramref name="id"/>. Every other message goes to <paramref name="other"/>.</summary>
    public async Task<JsonNode> ReceiveAsync(int id, CancellationToken ct, Func<JsonNode, Task>? other = null)
    {
        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith('{') || JsonNode.Parse(line) is not { } message) continue;
            if (message["method"] == null && message["id"]?.ToString() == id.ToString())
            {
                if (message["error"] != null) throw new Miss($"{name} request failed", retryAt);
                return message["result"] ?? throw new Miss($"Missing {name} result");
            }
            if (other != null) await other(message);
        }
        throw new Miss($"{name} server disconnected", retryAt);
    }

    public async ValueTask DisposeAsync()
    {
        Call.Stop(process);
        try { await stderr; } catch (Exception e) when (e is OperationCanceledException or IOException) { }
        process.Dispose();
    }
}
