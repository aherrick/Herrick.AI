namespace Herrick.AI;

/// <summary>
/// API list prices for well-known models, in US dollars per million tokens, as of December 2026. They count what a
/// monthly budget has spent and what a plan's answers would have cost. A price in ai.json replaces one here.
/// </summary>
internal static class Prices
{
    static readonly Dictionary<string, Price> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-6.1-sol"] = new(Input: 2m, Output: 10m, CachedInput: 0.10m),
        ["gpt-5.6-luna"] = new(Input: 0.20m, Output: 1.20m, CachedInput: 0.02m),
        ["claude-opus-5-5"] = new(Input: 4m, Output: 20m, CachedInput: 0.20m),
        ["gemini-3.5-flash-lite"] = new(Input: 0.30m, Output: 2.50m, CachedInput: 0.03m)
    };

    /// <summary>The model's list price, or null when it isn't known.</summary>
    public static Price? Of(string? model) => model == null ? null : Known.GetValueOrDefault(model);
}
