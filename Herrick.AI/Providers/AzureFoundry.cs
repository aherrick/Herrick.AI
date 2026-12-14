using System.Text.Json.Nodes;

namespace Herrick.AI.Providers;

/// <summary>
/// An Azure AI Foundry deployment, through its OpenAI-compatible chat completions endpoint. The model is the
/// deployment name, and api.endpointEnv names a variable holding a URL that ends in /openai/v1/.
/// </summary>
internal sealed class AzureFoundryApi : ApiProvider
{
    public AzureFoundryApi(Route route) : base(route)
    {
        if (string.IsNullOrWhiteSpace(route.EndpointEnv))
            throw new ArgumentException("Azure Foundry needs api.endpointEnv.");
    }

    public override (string Name, string Value)[] Headers(string key) => [("api-key", key)];

    protected override string Url(Call call)
    {
        var endpoint = Environment.GetEnvironmentVariable(Route.EndpointEnv!)?.Trim();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var root) ||
            root.Scheme != "https" || root.Query != "" || root.Fragment != "" ||
            root.UserInfo != "" || !root.AbsolutePath.EndsWith("/openai/v1/", StringComparison.Ordinal))
            throw new Miss("expected HTTPS Azure Foundry URL ending in /openai/v1/");
        return new Uri(root, "chat/completions").AbsoluteUri;
    }

    public override async Task<object> BodyAsync(Call call, CancellationToken ct)
    {
        var content = await call.PartsAsync(ChatCompletions.TextPart, ChatCompletions.ImagePart, ct);
        return new
        {
            model = Model,
            messages = ChatCompletions.Messages(call.Prompt.Instructions, content),
            max_completion_tokens = call.MaxOutputTokens,
            reasoning_effort = Effort,
            response_format = call.Schema is not { } schema ? null : new
            {
                type = "json_schema", json_schema = new { name = "answer", strict = true, schema }
            }
        };
    }

    public override Reply Parse(JsonNode doc) => ChatCompletions.Parse(doc, Model);
}
