namespace Herrick.AI;

/// <summary>
/// The ways to send a prompt, the same whether <see cref="HerrickAI"/> sends it from this app or
/// <see cref="HerrickDesktop"/> has Herrick.AI.Desktop send it.
/// </summary>
public abstract class HerrickClient
{
    private protected HerrickClient() { }

    /// <summary>
    /// When no connection can be tried, as when every allowance is used up or Herrick.AI.Desktop isn't running, wait
    /// until one can, and send the prompt then, instead of throwing <see cref="UnavailableException"/>. It still
    /// throws when a connection was tried and failed, or when none says when it can be tried again. Off by default.
    /// Cancel to stop waiting.
    /// </summary>
    public bool WaitForAvailability { get; set; }
    /// <summary>The clock for cooldowns, resets and waiting. Replace it only in tests.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Sends a prompt to the first connection that can answer it.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result> QueryAsync(string prompt, CancellationToken ct = default) =>
        QueryAsync(Prompt.From(prompt), ct);

    /// <summary>Sends a prompt followed by images (JPEG, PNG or WebP files) to the first connection that can answer it.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result> QueryAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        QueryAsync(Prompt.From(prompt, images), ct);

    /// <summary>
    /// Sends text and images in your order, with any instructions and JSON schema, to the first connection that can
    /// answer it. With a schema, only an answer that matches it comes back.
    /// </summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result> QueryAsync(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return SendAsync(prompt, null, null, ct);
    }

    /// <summary>
    /// Sends a prompt to the first connection that can answer it, and returns the answer as it is written. A connection
    /// that can't stream, such as Codex, gives its answer in one piece.
    /// </summary>
    public ResultStream StreamAsync(string prompt, CancellationToken ct = default) =>
        StreamAsync(Prompt.From(prompt), ct);

    /// <summary>Sends a prompt followed by images, and returns the answer as it is written.</summary>
    public ResultStream StreamAsync(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        StreamAsync(Prompt.From(prompt, images), ct);

    /// <summary>
    /// Sends text and images in your order, with any instructions, and returns the answer as it is written. A JSON
    /// answer must be read whole, so leave the schema out.
    /// </summary>
    public ResultStream StreamAsync(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        Validate(prompt);
        if (prompt.Schema != null)
        {
            throw new ArgumentException("A JSON answer must be read whole: use QueryAsync for one.");
        }
        return new((write, token) => SendAsync(prompt, null, write, token), ct);
    }

    /// <summary>Asks for a <typeparamref name="T"/>: its JSON schema is sent where supported, and the answer validated.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result<T>> QueryAsync<T>(string prompt, CancellationToken ct = default) =>
        QueryAsync<T>(Prompt.From(prompt), ct);

    /// <summary>Asks for a <typeparamref name="T"/> about a prompt followed by images.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public Task<Result<T>> QueryAsync<T>(string prompt, IEnumerable<string> images, CancellationToken ct = default) =>
        QueryAsync<T>(Prompt.From(prompt, images), ct);

    /// <summary>Asks for a <typeparamref name="T"/> about text and images in your order. Leave the prompt's schema out.</summary>
    /// <exception cref="UnavailableException">No connection answered. Its attempts say why.</exception>
    public async Task<Result<T>> QueryAsync<T>(Prompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Schema != null)
        {
            throw new ArgumentException("Leave Schema out when asking for a type: the type is the schema.");
        }
        var schema = TypedSchema.Of<T>();
        T data = default!;
        var result = await SendAsync(prompt with { Schema = schema.Json }, json => data = schema.Read<T>(json), null, ct);
        return new(result, data);
    }

    async Task<Result> SendAsync(Prompt prompt, Action<string>? read, Action<string>? stream, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Validate(prompt);
            try { return await SendOnceAsync(prompt, read, stream, ct); }
            // Only when nothing was sent: a prompt that failed could fail again each time a connection reopens.
            catch (UnavailableException e) when (WaitForAvailability && e.Attempts.All(a => a.Skipped) &&
                e.RetryAt is { } retry)
            {
                // At least a second, and at most an hour, as Task.Delay can't wait 50 days and a connection can reopen
                // sooner than it said.
                var wait = Math.Clamp((retry - Clock.GetUtcNow()).Ticks, TimeSpan.TicksPerSecond, TimeSpan.TicksPerHour);
                await Task.Delay(TimeSpan.FromTicks(wait), Clock, ct);
            }
        }
    }

    /// <summary>
    /// Sends a prompt without waiting for a connection to reopen. <paramref name="read"/> is given the answer's JSON and
    /// throws when it isn't what was asked for, and <paramref name="stream"/> the answer's text as it arrives.
    /// </summary>
    private protected abstract Task<Result> SendOnceAsync(Prompt prompt, Action<string>? read, Action<string>? stream,
        CancellationToken ct);

    static void Validate(Prompt prompt)
    {
        if (prompt.Parts.Any(p => p == null))
        {
            throw new ArgumentException("A prompt part is null.");
        }
        if (prompt.Parts.All(p => p.ImagePath == null && string.IsNullOrWhiteSpace(p.Value)))
        {
            throw new ArgumentException("Provide a prompt or image.");
        }
        foreach (var path in prompt.Images)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Missing input image", path);
            }
            _ = Call.Mime(path);
        }
    }
}
