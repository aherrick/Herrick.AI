using System.Text.Json;

namespace Herrick.AI;

internal sealed class TextLog(string? directory, Func<DateTimeOffset> now)
{
    static readonly object Gate = new();
    // A ${NAME} that isn't set leaves the folder empty, which means the usual one.
    readonly string folder = string.IsNullOrWhiteSpace(directory) ? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Herrick.AI", "logs") : directory;

    public string PathToday => Path.Combine(folder, $"herrick-ai-{now().UtcDateTime:yyyy-MM-dd}.txt");
    public string? Error { get; private set; }

    // Only allow diagnostic fields at the call sites. Never serialize a request or a response here.
    public void Write(string requestId, string kind, object details)
    {
        try
        {
            var entry = JsonSerializer.Serialize(new { time = now(), requestId, kind, details }, JsonSerializerOptions.Web);
            lock (Gate)
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(PathToday, entry + Environment.NewLine);
                Error = null;
            }
        }
        catch (Exception ex)
        {
            // Failed telemetry must never retry a billable request.
            Error = $"Cannot write Herrick.AI diagnostics ({ex.GetType().Name}).";
        }
    }
}
