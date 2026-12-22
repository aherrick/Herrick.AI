namespace Herrick.AI.Providers;

/// <summary>
/// Any other API that works like OpenAI's chat completions, such as OpenRouter, DeepSeek, Groq or Mistral. Its
/// endpoint is the API's base URL, such as https://openrouter.ai/api/v1, and its key is sent as a bearer token.
/// </summary>
internal sealed class OpenAICompatibleApi : ChatCompletionsApi
{
    public OpenAICompatibleApi(Route route) : base(route)
    {
        if (string.IsNullOrWhiteSpace(route.Endpoint))
            throw new ArgumentException(
                $"{route.Id} needs the API's base URL, such as \"endpoint\": \"https://openrouter.ai/api/v1\".");
    }

    public override (string Name, string Value)[] Headers(string key) => [("Authorization", "Bearer " + key)];

    // The full chat completions URL works too.
    protected override string Url(Call call)
    {
        var url = (HttpsEndpoint ?? throw new Miss("expected an HTTPS endpoint")).AbsoluteUri.TrimEnd('/');
        return url.EndsWith("/chat/completions", StringComparison.Ordinal) ? url : url + "/chat/completions";
    }
}
