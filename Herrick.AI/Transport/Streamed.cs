using System.Text;
using System.Text.Json.Nodes;

namespace Herrick.AI;

/// <summary>
/// A streamed answer, read one event at a time: each event's text is passed on as it arrives, and the events add up
/// to the JSON the API would have sent whole, so the provider reads it as usual. Each attempt reads into a new one.
/// </summary>
internal abstract class Streamed
{
    /// <summary>The answer's text so far.</summary>
    protected StringBuilder Text { get; } = new();

    /// <summary>Adds a piece of the answer's text, and passes it on.</summary>
    protected void Add(string piece, Call call)
    {
        Text.Append(piece);
        call.Write(piece);
    }

    /// <summary>Takes in one event, writing its text with <see cref="Call.Write"/>. An error event throws a miss.</summary>
    public abstract void Read(JsonNode e, Call call);

    /// <summary>The whole answer as the API would have sent it, or null when the stream ended before it began.</summary>
    public abstract JsonNode? Whole { get; }
}
