namespace Herrick.AI.Providers;

internal sealed class AzureFoundryProvider : Provider
{
    public AzureFoundryProvider(Route route) : base(route)
    {
        if (route.Mode != "api" || string.IsNullOrWhiteSpace(route.EndpointEnv))
            throw new ArgumentException("Azure Foundry requires api with an endpointEnv.");
    }

    public override async Task<Reply> QueryApiAsync(ApiCall api, CancellationToken ct)
    {
        var endpoint = Route.Endpoint ?? Environment.GetEnvironmentVariable(Route.EndpointEnv!)?.Trim();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var root) ||
            root.Scheme != "https" || root.Query != "" || root.Fragment != "" ||
            root.UserInfo != "" || !root.AbsolutePath.EndsWith("/openai/v1/", StringComparison.Ordinal))
            throw new Miss("expected HTTPS Azure Foundry URL ending in /openai/v1/");

        var content = await api.PartsAsync(
            text => new { type = "text", text },
            image => new { type = "image_url", image_url = new { url = image.Url } }, ct);
        var messages = new List<object>();
        if (api.Instructions != null) messages.Add(new { role = "system", content = api.Instructions });
        messages.Add(new { role = "user", content });

        var schema = api.Schema;
        var body = new
        {
            model = Route.Model,
            messages,
            max_completion_tokens = api.MaxOutputTokens,
            reasoning_effort = Effort,
            response_format = api.Request.JsonOnly ? (object)new { type = "json_object" } : schema == null ? null : new
            {
                type = "json_schema", json_schema = new { name = "answer", strict = true, schema }
            }
        };
        return await api.PostAsync(new Uri(root, "chat/completions").AbsoluteUri, body, doc => ChatCompletions.Parse(doc, Route.Model), ct, ("api-key", api.Key));
    }
}
