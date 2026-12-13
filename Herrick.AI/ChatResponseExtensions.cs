using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Herrick.AI;

public sealed record RoutingDetails(string Provider, string Transport, IReadOnlyList<Attempt> Attempts)
{
    public int FallbackCount => Math.Max(0, Attempts.Count(a => !a.Skipped) - 1);
    public decimal? CostUsd => Attempts[^1].Usage?.CostUsd;
    public decimal? ApiEquivalentUsd => Attempts[^1].Usage?.ApiEquivalentUsd;
    public Limit[]? RemainingQuota => Attempts[^1].Limits;
    public string? JsonRepair { get; internal set; } = Attempts[^1].JsonRepair;
}

public static class ChatResponseExtensions
{
    const string RoutingKey = "Herrick.AI.Routing";
    static readonly ConditionalWeakTable<ChatResponse, CachedJson> Cache = new();

    sealed class CachedJson(ChatResponse response, JsonSerializerOptions options, Action<string>? log)
    {
        public JsonSerializerOptions Options => options;
        public readonly Lazy<CleanJson> Json = new(() =>
        {
            var clean = JsonRepair.Read(response.Text);
            if (clean.Repair != null) log?.Invoke(clean.Repair);
            return clean;
        });
        public readonly Lazy<CleanJson> StringValue = new(() => JsonRepair.Read(response.Text, keepString: true));
    }

    internal static ChatResponse Create(Result<string> result, JsonSerializerOptions options, Action<string> log)
    {
        var route = new RoutingDetails(result.Provider, result.Route.Mode, result.Attempts);
        var usage = result.Usage;
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, result.Data))
        {
            ModelId = result.Model,
            ConversationId = null,
            ResponseId = result.Attempts[^1].RequestId,
            FinishReason = ChatFinishReason.Stop,
            Usage = usage == null ? null : new UsageDetails
            {
                InputTokenCount = usage.InputTokens, OutputTokenCount = usage.OutputTokens,
                CachedInputTokenCount = usage.CachedInputTokens, TotalTokenCount = usage.TotalTokens,
                ReasoningTokenCount = usage.ThinkingTokens
            },
            RawRepresentation = result.Text,
            AdditionalProperties = new() { [RoutingKey] = route }
        };
        Cache.Add(response, new(response, options, repair => { route.JsonRepair = repair; log(repair); }));
        return response;
    }

    public static RoutingDetails GetRoutingDetails(this ChatResponse response) =>
        response.AdditionalProperties?.TryGetValue(RoutingKey, out var value) == true && value is RoutingDetails details
            ? details : throw new InvalidOperationException("No Herrick.AI routing details on this response.");

    static CachedJson For(ChatResponse response) =>
        Cache.GetValue(response, r => new(r, JsonSerializerOptions.Web, null));

    public static string AsJson(this ChatResponse response) => For(response).Json.Value.Text;

    public static T AsJson<T>(this ChatResponse response, JsonSerializerOptions? options = null)
    {
        var cached = For(response);
        var json = typeof(T) == typeof(string) ? cached.StringValue.Value : cached.Json.Value;
        return JsonSerializer.Deserialize<T>(json.Text, options ?? cached.Options)
            ?? throw new JsonException("Response deserialized to null.");
    }

    public static bool TryAsJson<T>(this ChatResponse response, out T? value, JsonSerializerOptions? options = null)
    {
        try { value = response.AsJson<T>(options); return true; }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            value = default;
            return false;
        }
    }
}
