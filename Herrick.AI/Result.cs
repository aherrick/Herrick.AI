namespace Herrick.AI;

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

    public string Text { get; }
    public Route Route { get; }
    public string Provider => Route.Provider;
    public string Model { get; }
    public IReadOnlyList<Attempt> Attempts { get; }
    public Usage? Usage => Attempts[^1].Usage;
    public Limit[]? Limits => Attempts[^1].Limits;
    public string? JsonRepair => json.IsValueCreated ? json.Value.Repair : null;
    public string AsJson() => json.Value.Text;
}

public sealed class Result<T> : Result
{
    internal Result(Result result, T data) : base(result) => Data = data;
    public T Data { get; }
}
