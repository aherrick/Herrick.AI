namespace Herrick.AI.Providers;

/// <summary>
/// An Azure AI Foundry deployment, through its OpenAI-compatible chat completions endpoint. The model is the
/// deployment name, and api.endpoint is a URL that ends in /openai/v1/, usually "${NAME}" for a variable holding it.
/// </summary>
internal sealed class AzureFoundryApi : ChatCompletionsApi
{
    public AzureFoundryApi(Route route) : base(route)
    {
        if (string.IsNullOrWhiteSpace(route.Endpoint))
            throw new ArgumentException($"{route.Id} needs an endpoint, such as \"endpoint\": \"${{MY_FOUNDRY_URL}}\".");
    }

    public override (string Name, string Value)[] Headers(string key) => [("api-key", key)];

    protected override string Url(Call call) =>
        HttpsEndpoint is { } root && root.AbsolutePath.EndsWith("/openai/v1/", StringComparison.Ordinal)
            ? new Uri(root, "chat/completions").AbsoluteUri
            : throw new Miss("expected HTTPS Azure Foundry URL ending in /openai/v1/");
}
