namespace Herrick.AI.Providers;

internal abstract class LocalServerProvider : Provider
{
    protected LocalServerProvider(Route route) : base(route)
    {
        if (route.Mode != "local") throw new ArgumentException($"{route.Provider} requires local settings.");
        if (route.Endpoint != null) _ = Server(route.Endpoint);
    }

    public override bool UsesHttp => true;

    protected static string Server(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo != "" || uri.Query != "" ||
            uri.Fragment != "" || uri.AbsolutePath.TrimEnd('/') is not ("" or "/v1"))
            throw new ArgumentException("A local model server needs a loopback HTTP(S) URL.");
        return uri.GetLeftPart(UriPartial.Authority);
    }
}
