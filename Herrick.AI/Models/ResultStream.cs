using System.Threading.Channels;

namespace Herrick.AI;

/// <summary>
/// An answer read as it is written. Read its text with <c>await foreach</c>; once it has all been read,
/// <see cref="Result"/> has the whole answer, the connection that gave it and every attempt. The prompt is sent when
/// reading starts. A connection that fails before it writes anything is passed over as usual, but one that fails
/// partway through ends the reading with <see cref="UnavailableException"/>, as the text already read can't be taken
/// back. Stopping early cancels the prompt. Read it once.
/// </summary>
/// <example><code>
/// var answer = ai.StreamAsync("Tell me a story.");
/// await foreach (var text in answer) Console.Write(text);
/// Console.WriteLine($" ({answer.Result.Route.Id})");
/// </code></example>
public sealed class ResultStream : IAsyncEnumerable<string>
{
    readonly Func<Action<string>, CancellationToken, Task<Result>> send;
    readonly CancellationToken ct;
    Result? result;
    int reading;

    internal ResultStream(Func<Action<string>, CancellationToken, Task<Result>> send, CancellationToken ct) =>
        (this.send, this.ct) = (send, ct);

    /// <summary>The whole answer, once all of it has been read.</summary>
    /// <exception cref="InvalidOperationException">The answer hasn't been read to the end.</exception>
    public Result Result => result ?? throw new InvalidOperationException("Read the whole answer first.");

    /// <summary>Sends the prompt, and returns its answer's text as it arrives.</summary>
    /// <exception cref="UnavailableException">No connection answered, or the one answering failed partway through.</exception>
    public async IAsyncEnumerator<string> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref reading, 1) == 1) throw new InvalidOperationException("An answer can be read once.");
        var pieces = Channel.CreateUnbounded<string>(new() { SingleReader = true, SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
        var sending = SendAsync();
        try
        {
            while (await pieces.Reader.WaitToReadAsync(stop.Token))
                while (pieces.Reader.TryRead(out var piece))
                    yield return piece;
            result = await sending;
        }
        finally
        {
            // Reading that stops early stops the prompt too.
            await stop.CancelAsync();
            try { await sending; }
            catch (Exception) { }
        }

        // The work runs beside the reading, and the reader's own code never runs inside it.
        async Task<Result> SendAsync()
        {
            try { return await send(piece => pieces.Writer.TryWrite(piece), stop.Token); }
            finally { pieces.Writer.TryComplete(); }
        }
    }
}
