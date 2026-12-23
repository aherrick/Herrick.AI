namespace Herrick.AI;

/// <summary>
/// A prompt that carries more than a string: text and images in any order, standing instructions, and a JSON schema
/// for the answer. For plain text, or text followed by images, pass a string and image paths instead.
/// </summary>
/// <example><code>
/// var prompt = new Prompt("Which house is older?", "First:", Part.Image("a.jpg"), "Second:", Part.Image("b.jpg"))
/// {
///     Instructions = "You date houses from photos.",
/// };
/// </code></example>
public sealed record Prompt
{
    /// <summary>A prompt from text and images, in the order the model reads them. A string converts to text.</summary>
    public Prompt(params IEnumerable<Part> parts) => Parts = [.. parts];

    /// <summary>The text and images, in the order the model reads them.</summary>
    public IReadOnlyList<Part> Parts { get; }

    /// <summary>
    /// Standing instructions, such as a role or rules to follow. Sent as the system prompt where the connection has
    /// one, and before the parts where it doesn't.
    /// </summary>
    public string? Instructions { get; init; }

    /// <summary>
    /// A JSON schema the answer must match. Connections that can enforce a schema are given it, the others are asked
    /// to follow it, and an answer that doesn't match counts as a failure, so the next connection is tried. Read the
    /// answer with <see cref="Result.AsJson"/>.
    /// </summary>
    public string? Schema { get; init; }

    internal static readonly Prompt None = new();

    internal static Prompt From(string text, IEnumerable<string>? images = null) =>
        new([Part.Text(text), .. (images ?? []).Select(Part.Image)]);

    /// <summary>The image files, in prompt order.</summary>
    internal IEnumerable<string> Images => Parts.Select(part => part.ImagePath).OfType<string>();

    internal bool HasImages => Images.Any();

    /// <summary>Builds a provider's content list, in prompt order. Instructions are not part of it.</summary>
    internal async Task<List<object>> PartsAsync(Func<string, object> text, Func<Call.Image, object> image,
        CancellationToken ct)
    {
        var parts = new List<object>();
        foreach (var part in Parts)
        {
            parts.Add(part.ImagePath is { } path
                ? image(new(Call.Mime(path), Convert.ToBase64String(await File.ReadAllBytesAsync(path, ct))))
                : text(part.Value!));
        }
        return parts;
    }
}

/// <summary>
/// A piece of a prompt: text, or an image file. A string converts to text, so parts can be written as
/// <c>["Which house is older?", Part.Image("a.jpg"), Part.Image("b.jpg")]</c>.
/// </summary>
public sealed class Part
{
    Part(string? value, string? imagePath) => (Value, ImagePath) = (value, imagePath);

    // Exactly one of these is set.
    internal string? Value { get; }
    internal string? ImagePath { get; }

    /// <summary>Text.</summary>
    public static Part Text(string text) => new(text ?? throw new ArgumentNullException(nameof(text)), null);

    /// <summary>An image file: JPEG, PNG or WebP.</summary>
    public static Part Image(string path) => new(null, path ?? throw new ArgumentNullException(nameof(path)));

    /// <summary>Text.</summary>
    public static implicit operator Part(string text) => Text(text);
}
