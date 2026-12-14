namespace Herrick.AI;

/// <summary>An answer, the connection that gave it, and every attempt made along the way.</summary>
public class Result
{
    readonly Lazy<CleanJson> json;

    internal Result(string text, Route route, string model, IReadOnlyList<Attempt> attempts, Action<string> logRepair,
        CleanJson? clean = null)
    {
        Text = text;
        Route = route;
        Model = model;
        Attempts = attempts;
        // Cleaning is optional and done once. It never sends another request.
        json = new(() =>
        {
            var value = clean ?? Herrick.AI.JsonRepair.Read(Text);
            if (clean == null && value.Repair != null) logRepair(value.Repair);
            return value;
        });
        if (clean != null) _ = json.Value;
    }

    internal Result(Result result)
    {
        Text = result.Text;
        Route = result.Route;
        Model = result.Model;
        Attempts = result.Attempts;
        json = result.json;
    }

    /// <summary>The provider's answer, unchanged.</summary>
    public string Text { get; }
    /// <summary>The connection that answered.</summary>
    public Route Route { get; }
    /// <summary>The provider that answered, such as "claude".</summary>
    public string Provider => Route.Provider;
    /// <summary>The model that answered, as reported, or else the configured one.</summary>
    public string Model { get; }
    /// <summary>Every connection tried for this answer, in order. The last one answered.</summary>
    public IReadOnlyList<Attempt> Attempts { get; }
    /// <summary>Tokens and costs of the answer, as reported.</summary>
    public Usage? Usage => Attempts[^1].Usage;
    /// <summary>What the answering connection has left, as last reported.</summary>
    public IReadOnlyList<Limit>? Limits => Attempts[^1].Limits;
    /// <summary>What <see cref="AsJson"/> fixed, once it has run.</summary>
    public string? JsonRepair => json.IsValueCreated ? json.Value.Repair : null;
    /// <summary>The answer as clean JSON, with wrappers and common mistakes fixed. Throws when none can be recovered.</summary>
    public string AsJson() => json.Value.Text;
}

/// <summary>An answer read into <typeparamref name="T"/> after validation against its schema.</summary>
public sealed class Result<T> : Result
{
    internal Result(Result result, T data) : base(result) => Data = data;
    /// <summary>The answer, read into a <typeparamref name="T"/>.</summary>
    public T Data { get; }
}
