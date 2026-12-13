using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

namespace Herrick.AI;

/// <summary>Routes one independent user prompt per call, without conversation history.</summary>
public sealed class HerrickChatClient : IChatClient
{
    volatile AiClient client;
    readonly IDisposable? subscription;

    public HerrickChatClient() : this(AiClient.Load()) { }
    public HerrickChatClient(Settings settings) : this(new AiClient(settings)) { }
    public HerrickChatClient(AiClient client) => this.client = client;

    public HerrickChatClient(IConfiguration configuration) : this(HerrickAI.Load(configuration))
    {
        subscription = ChangeToken.OnChange(configuration.GetReloadToken, () =>
        {
            try
            {
                client = HerrickAI.Load(configuration);
                ReloadError = null;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or System.Text.Json.JsonException)
            {
                ReloadError = e;
            }
        });
    }

    public Exception? ReloadError { get; private set; }
    public Task<CodexUsage> GetCodexUsageAsync(bool refresh = false, CancellationToken ct = default) =>
        client.GetCodexUsageAsync(refresh, ct);
    public void Dispose() => subscription?.Dispose();

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey != null) return null;
        if (serviceType == typeof(AiClient)) return client;
        if (serviceType == typeof(ChatClientMetadata)) return new ChatClientMetadata("Herrick.AI");
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public Task<ChatResponse> ChatAsync(string prompt, ResponseFormat format = ResponseFormat.Text,
        CancellationToken ct = default) => client.ChatAsync(prompt, format, ct);

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (options?.Tools?.Count > 0) throw new NotSupportedException("Tool calls aren't supported by this adapter.");
        if (options?.ConversationId != null || options?.ContinuationToken != null || options?.AllowBackgroundResponses == true)
            throw new NotSupportedException("Herrick.AI does not support conversation IDs or background continuations.");

        var current = client;
        var instructions = new StringBuilder(options?.Instructions);
        ChatMessage? prompt = null;
        foreach (var message in messages)
        {
            if (prompt != null || message.Role != ChatRole.System && message.Role != ChatRole.User)
                throw new NotSupportedException("Send one user prompt per call. Conversation history is unsupported.");
            if (message.Role == ChatRole.System) instructions.AppendLine().Append(message.Text);
            else prompt = message;
        }
        if (prompt == null) throw new ArgumentException("Supply one user prompt.", nameof(messages));

        var parts = new List<Part>();
        DirectoryInfo? temp = null;
        try
        {
            foreach (var content in prompt.Contents)
            {
                if (content is TextContent text) parts.Add(new(Text: text.Text));
                else if (content is DataContent data)
                {
                    var extension = data.MediaType switch
                    {
                        "image/jpeg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp",
                        _ => throw new NotSupportedException("Use JPEG, PNG or WebP image data.")
                    };
                    temp ??= Directory.CreateTempSubdirectory("herrick-images-");
                    var path = Path.Combine(temp.FullName, $"{parts.Count}{extension}");
                    await File.WriteAllBytesAsync(path, data.Data, cancellationToken);
                    parts.Add(new(ImagePath: path));
                }
                else throw new NotSupportedException($"Unsupported content {content.GetType().Name}.");
            }

            var json = options?.ResponseFormat as ChatResponseFormatJson;
            var request = new Request(parts, instructions.ToString(), json?.Schema?.GetRawText())
            {
                JsonOnly = json is { Schema: null },
                MaxOutputTokens = options?.MaxOutputTokens
            };
            var result = await current.QueryAsync(request, cancellationToken);
            return current.ToChatResponse(result);
        }
        finally
        {
            try { temp?.Delete(true); } catch (IOException) { }
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Wait for a validated winner before exposing any output from a fallback chain.
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }
}
