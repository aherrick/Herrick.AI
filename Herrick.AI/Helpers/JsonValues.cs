using System.Text.Json.Nodes;

namespace Herrick.AI;

/// <summary>Lenient reads for usage numbers, which are informative: an odd value must never fail a good answer.</summary>
internal static class JsonValues
{
    public static long? Long(this JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
    public static double? Double(this JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;
}
