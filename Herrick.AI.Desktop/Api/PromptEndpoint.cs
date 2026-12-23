using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// Answers the prompts that apps send with HerrickDesktop, each with its own app's connections. Prompts and answers are
/// in OpenAI's chat format, which every version of HerrickDesktop speaks: the instructions are the system message, then
/// come the text and images, as data URLs, and a JSON schema is the response format. An answer also has a herrick object,
/// which a stream sends last: the model the settings name, and what every attempt cost.
/// </summary>
static partial class PromptEndpoint
{
    [GeneratedRegex("^data:image/(png|jpeg|webp);base64,")]
    private static partial Regex DataUrl();

    public static void MapPrompts(this WebApplication app) => app.MapPost("/v1/chat/completions", AnswerAsync);

    static async Task<IResult> AnswerAsync(HttpContext context, Gateway gateway)
    {
        var ct = context.RequestAborted;
        var folder = Directory.CreateTempSubdirectory("herrick-ai-desktop-");
        try
        {
            var client = gateway.For(context.Request);
            var (prompt, stream) = await ReadAsync(context.Request, folder.FullName, ct);
            if (stream)
            {
                await StreamAsync(context.Response, client.StreamAsync(prompt, ct), ct);
                return Results.Empty;
            }
            var result = await client.QueryAsync(prompt, ct);
            var content = prompt.Schema == null ? result.Text : result.AsJson();
            return Results.Json(new
            {
                model = result.Model, choices = new[] { new { message = new { content } } }, herrick = Herrick(result)
            });
        }
        // The app's settings or its prompt can't be used.
        catch (ArgumentException e) { return Results.Json(Error(e.Message, []), statusCode: 400); }
        catch (UnavailableException e) { return Results.Json(Error(e.Message, e.Attempts), statusCode: 503); }
        finally
        {
            try { folder.Delete(true); }
            catch (IOException) { }
        }
    }

    // The prompt, and whether to stream its answer. A prompt takes its images as files, so they're saved in the folder.
    static async Task<(Prompt Prompt, bool Stream)> ReadAsync(HttpRequest request, string folder, CancellationToken ct)
    {
        var body = (await JsonNode.ParseAsync(request.Body, cancellationToken: ct))!;
        var messages = body["messages"]!.AsArray();
        var parts = new List<Part>();
        var images = 0;
        foreach (var part in messages[^1]!["content"]!.AsArray())
        {
            if ((string?)part!["image_url"]?["url"] is { } url)
            {
                var start = DataUrl().Match(url);
                var path = Path.Combine(folder, $"image-{++images}.{start.Groups[1].Value}");
                await File.WriteAllBytesAsync(path, Convert.FromBase64String(url[start.Length..]), ct);
                parts.Add(Part.Image(path));
            }
            else if (Text(part["text"]) is { } text)
            {
                parts.Add(text);
            }
        }
        var prompt = new Prompt(parts)
        {
            Instructions = messages.Count > 1 ? Text(messages[0]!["content"]) : null,
            Schema = body["response_format"]?["json_schema"]?["schema"]?.ToJsonString()
        };
        return (prompt, (bool?)body["stream"] == true);

        // Empty text is left out, as some APIs refuse it.
        static string? Text(JsonNode? node) => (string?)node is { Length: > 0 } text ? text : null;
    }

    // The answer as it is written. Nothing is sent before its first piece, so a prompt no connection can answer still
    // gets an error status. A connection that fails after that ends the stream with an error instead.
    static async Task StreamAsync(HttpResponse response, ResultStream answer, CancellationToken ct)
    {
        await using var pieces = answer.GetAsyncEnumerator(ct);
        var more = await pieces.MoveNextAsync();
        response.ContentType = "text/event-stream";
        try
        {
            for (; more; more = await pieces.MoveNextAsync())
            {
                await SendAsync(new { choices = new[] { new { delta = new { content = pieces.Current } } } });
            }
            await SendAsync(new { herrick = Herrick(answer.Result) });
        }
        catch (UnavailableException e) { await SendAsync(Error("The answer stopped partway: " + e.Message, e.Attempts)); }

        async Task SendAsync(object chunk)
        {
            await response.WriteAsync($"data: {JsonSerializer.Serialize(chunk, JsonSerializerOptions.Web)}\n\n", ct);
            await response.Body.FlushAsync(ct);
        }
    }

    static object Herrick(Result result) => new { model = result.Route.Model, attempts = result.Attempts };

    static object Error(string message, IReadOnlyList<Attempt> attempts) =>
        new { error = new { message }, herrick = new { attempts } };
}
