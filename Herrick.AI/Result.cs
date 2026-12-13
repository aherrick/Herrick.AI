namespace Herrick.AI;

public sealed class Result
{
    readonly Lazy<CleanJson> json;
    internal Result(string text, Route route, string model, IReadOnlyList<Attempt> attempts, Action<string> logRepair)
    {
        Text = text;
        Route = route;
        Model = model;
        Attempts = attempts;
        json = new(() =>
        {
            var clean = Herrick.AI.JsonRepair.Read(Text);
            if (clean.Repair != null) logRepair(clean.Repair);
            return clean;
        });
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
