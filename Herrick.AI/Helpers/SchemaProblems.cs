using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Herrick.AI;

/// <summary>
/// What's wrong with an answer that doesn't match its schema, one line per problem, as in
/// "/house/depth: 3.7 should be at least 4". A mismatch's status names the first, after "schema mismatch: ".
/// </summary>
internal static class SchemaProblems
{
    static readonly JsonSerializerOptions Quoted = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The problems with an answer, or none when it matches.</summary>
    public static IReadOnlyList<string> Find(JsonSchema schema, JsonNode? answer)
    {
        var results = schema.Evaluate(answer, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (results.IsValid) return [];
        var problems = results.Details.Prepend(results)
            .Where(result => result.Errors != null)
            .SelectMany(result => result.Errors!.Select(error => Line(result, error.Key, error.Value, answer)))
            .Distinct().ToList();
        return problems.Count > 0 ? problems : ["it doesn't match the schema"];
    }

    /// <summary>Throws a miss naming the first problem, unless the answer matches.</summary>
    public static void Check(JsonSchema schema, string json)
    {
        var answer = JsonNode.Parse(json);
        // The quick check, and only for an answer that fails it, the slower one that names each problem.
        if (!schema.Evaluate(answer).IsValid) throw Mismatch(Find(schema, answer));
    }

    public static Miss Mismatch(IReadOnlyList<string> problems) => new(problems.Count switch
    {
        0 => "schema mismatch",
        1 => $"schema mismatch: {problems[0]}",
        _ => $"schema mismatch: {problems[0]} (and {problems.Count - 1} more)"
    });

    // As in "/house/sections/0/openings/1/kind: Value should match one of the values specified by the enum, not "door"".
    // A property the schema doesn't list fails against a schema of false, whose message reads as nonsense, so that one
    // is said plainly.
    static string Line(EvaluationResults result, string keyword, string message, JsonNode? answer)
    {
        var at = result.InstanceLocation.ToString() is { Length: > 0 } path ? path : "the answer";
        if (keyword == "") return $"{at}: isn't allowed here";
        return result.InstanceLocation.TryEvaluate(answer, out var value) && Short(value) is { } quoted
            ? $"{at}: {message}, not {quoted}" : $"{at}: {message}";
    }

    // A value short enough to quote: a number, true, false, null, or a string cut to about 40 characters. Objects and
    // arrays aren't quoted.
    static string? Short(JsonNode? value) => value switch
    {
        null => "null",
        JsonValue => value.ToJsonString(Quoted) is var json && json.Length > 42 ? json[..40] + "…\"" : json,
        _ => null
    };
}
