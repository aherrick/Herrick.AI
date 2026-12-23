using System.Text;
using System.Text.Json;

namespace Herrick.AI;

internal sealed record CleanJson(string Text, string? Repair);

internal static class JsonRepair
{
    const int MaxDepth = 64;
    static readonly JsonDocumentOptions Strict = new() { MaxDepth = MaxDepth, AllowDuplicateProperties = false };

    public static CleanJson Read(string raw, bool keepString = false)
    {
        var text = raw.Trim();
        var repairs = new List<string>();
        for (var pass = 0; pass < 5 && text.Length > 0; pass++)
        {
            // Parse before looking for wrappers. A valid JSON string may contain fences.
            if (TryRead(text, out var decoded))
            {
                if (!keepString && decoded?.Trim() is { } inner && LooksWrapped(inner))
                {
                    try
                    {
                        var nested = Read(inner, keepString: true);
                        repairs.Add("decoded string");
                        if (nested.Repair != null)
                        {
                            repairs.Add(nested.Repair);
                        }
                        return new(nested.Text, string.Join(", ", repairs));
                    }
                    catch (JsonException) { /* Keep a legitimate string that only resembles JSON. */ }
                }
                return repairs.Count == 0 ? new(raw, null) : new(text, string.Join(", ", repairs));
            }
            if (text.Length > 4_000_000) break;
            var unwrapped = Unwrap(text);
            if (unwrapped != text)
            {
                repairs.Add("removed wrapper");
                text = unwrapped;
                continue;
            }
            if (text[0] is not ('{' or '[')) break;
            var fixedText = Normalize(text, repairs);
            if (!TryRead(fixedText, out _)) break;
            return new(fixedText, string.Join(", ", repairs.Distinct()));
        }
        throw new JsonException("The response does not contain a complete recoverable JSON value.");
    }

    static bool TryRead(string text, out string? decoded)
    {
        decoded = null;
        try
        {
            using var doc = JsonDocument.Parse(text, Strict);
            if (doc.RootElement.ValueKind == JsonValueKind.String) decoded = doc.RootElement.GetString();
            return true;
        }
        catch (JsonException) { return false; }
    }

    static bool LooksWrapped(string s) => s.StartsWith('{') || s.StartsWith('[') ||
        s.StartsWith("```") || s.StartsWith("'''") || s.StartsWith("~~~");

    static string Unwrap(string text)
    {
        if (text[0] is '{' or '[') return text;
        foreach (var fence in new[] { "```", "'''", "~~~", "`", "'" })
        {
            int start = text.IndexOf(fence, StringComparison.Ordinal);
            if (start < 0 || (fence.Length == 1 && start != 0)) continue;
            int end = text.LastIndexOf(fence, StringComparison.Ordinal);
            if (end <= start) continue;
            var content = text[(start + fence.Length)..end].Trim();
            if (content.StartsWith("json", StringComparison.OrdinalIgnoreCase)) content = content[4..].TrimStart();
            return content;
        }
        int first = text.AsSpan().IndexOfAny('{', '[');
        return first > 0 ? text[first..] : text;
    }

    // Only fix syntax outside quoted values. Never invent missing values or finish a cut-off string.
    static string Normalize(string text, List<string> repairs)
    {
        var output = new StringBuilder(text.Length);
        var closers = new Stack<char>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '"' or '\'')
            {
                if (c == '\'') repairs.Add("single quotes");
                output.Append('"');
                while (++i < text.Length && text[i] != c)
                {
                    char ch = text[i];
                    if (ch == '\\')
                    {
                        if (++i == text.Length) throw new JsonException();
                        if (c != '\'' || text[i] != '\'') output.Append('\\');
                        output.Append(text[i]);
                    }
                    else
                    {
                        if (ch == '"') output.Append('\\');
                        output.Append(ch);
                    }
                }
                if (i == text.Length) throw new JsonException("Unterminated JSON string.");
                output.Append('"');
                continue;
            }
            if (c is '{' or '[')
            {
                if (closers.Count >= MaxDepth) throw new JsonException("JSON is too deeply nested.");
                closers.Push(c == '{' ? '}' : ']');
            }
            if (c is '}' or ']')
            {
                if (!closers.TryPop(out var expected) || c != expected) throw new JsonException("Mismatched JSON brackets.");
                if (closers.Count == 0)
                {
                    var suffix = text.AsSpan(i + 1).Trim();
                    if (!suffix.IsEmpty)
                    {
                        if (suffix.IndexOfAny("{}[]") >= 0) throw new JsonException("Ambiguous JSON.");
                        repairs.Add("removed prose");
                    }
                    return output.Append(c).ToString();
                }
            }
            if (c == ',')
            {
                var tail = text.AsSpan(i + 1).TrimStart();
                if (tail.IsEmpty || tail[0] is ']' or '}')
                {
                    repairs.Add("trailing comma");
                    continue;
                }
            }
            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i + 1 < text.Length && (char.IsLetterOrDigit(text[i + 1]) || text[i + 1] is '_' or '-')) i++;
                var word = text.AsSpan(start, i - start + 1);
                if (text.AsSpan(i + 1).TrimStart().StartsWith(":"))
                {
                    repairs.Add("unquoted keys");
                    output.Append('"').Append(word).Append('"');
                }
                else output.Append(word);
                continue;
            }
            output.Append(c);
        }
        if (closers.Count > 0) repairs.Add("closed missing brackets");
        while (closers.TryPop(out var closer)) output.Append(closer);
        return output.ToString();
    }
}
