using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// An OpenAI-compatible chat endpoint, so any tool that takes a base URL can use your connections with failover.
/// Each request is a fresh prompt: the conversation it carries is written out as that prompt. Images arrive as data
/// URLs, and stay where they are in the conversation. A json_schema response format is enforced and checked. A
/// streamed answer arrives as it is written, except JSON, which is checked whole and so arrives in one chunk. Tool
/// calls are not supported. An app names itself with an X-Herrick-App header, and may send its own ai.json, as one
/// line of JSON, in X-Herrick-Settings: its connections then answer instead of the Desktop's. An answer says which
/// connection gave it and what every attempt cost, in its herrick object, which a stream sends with its last chunk.
/// </summary>
static partial class OpenAIEndpoints
{
    const string ModelId = "herrick-ai";
    [GeneratedRegex("^data:image/(png|jpeg|webp);base64,", RegexOptions.IgnoreCase)]
    private static partial Regex DataUrl();

    sealed class BadRequest(string message) : Exception(message);

    sealed record Chat(Prompt Prompt, bool Json, bool Stream, bool StreamUsage);

    public static void MapOpenAI(this WebApplication app)
    {
        app.MapGet("/v1/models", () => Results.Json(new
        {
            @object = "list",
            data = new[] { new { id = ModelId, @object = "model", created = 0L, owned_by = "herrick-ai" } }
        }));
        app.MapPost("/v1/chat/completions", CompleteAsync);
    }

    static async Task<IResult> CompleteAsync(HttpContext context, Gateway gateway)
    {
        var ct = context.RequestAborted;
        Gateway.App.Value = App(context.Request);
        HerrickAI client;
        try { client = gateway.For(context.Request); }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return Error(400, "The app's ai.json: " + e.Message, "invalid_request_error");
        }
        var folder = Directory.CreateTempSubdirectory("herrick-ai-desktop-");
        try
        {
            var chat = await ReadAsync(context.Request, folder.FullName, ct);
            if (chat.Stream && !chat.Json)
            {
                await StreamAsync(context.Response, client.StreamAsync(chat.Prompt, ct), chat.StreamUsage, ct);
                return Results.Empty;
            }
            var result = await client.QueryAsync(chat.Prompt, ct);
            var text = chat.Json ? JsonOrText(result) : result.Text;
            context.Response.Headers["x-herrick-connection"] = result.Route.Id;
            return chat.Stream ? Events(result, text, chat.StreamUsage) : Results.Json(Completion(result, text));
        }
        catch (BadRequest e) { return Error(400, e.Message, "invalid_request_error"); }
        // The SDK rejects an empty prompt or an unsupported image type.
        catch (ArgumentException e) { return Error(400, e.Message, "invalid_request_error"); }
        catch (UnavailableException e)
        {
            if (e.RetryAt is { } retry)
                context.Response.Headers.RetryAfter =
                    Math.Max(1, (int)Math.Ceiling((retry - DateTimeOffset.UtcNow).TotalSeconds)).ToString();
            // When every connection was skipped, nothing was sent, so the same request can come back later. Otherwise
            // the connections that tried it failed.
            return e.Attempts.All(a => a.Skipped)
                ? Error(503, "No connection can answer now: " + e.Message, "unavailable", e.Attempts)
                : Error(502, "No connection answered: " + e.Message, "failed", e.Attempts);
        }
        finally
        {
            try { folder.Delete(true); }
            catch (IOException) { }
        }
    }

    static async Task<Chat> ReadAsync(HttpRequest request, string folder, CancellationToken ct)
    {
        if (!request.HasJsonContentType()) throw new BadRequest("Send the request as JSON.");
        JsonNode? body;
        try { body = await JsonNode.ParseAsync(request.Body, cancellationToken: ct); }
        catch (JsonException) { throw new BadRequest("The request is not valid JSON."); }
        if (Get(body, "messages") is not JsonArray { Count: > 0 } messages) throw new BadRequest("Send at least one message.");
        if (Get(body, "tools") is JsonArray { Count: > 0 } || Get(body, "functions") != null)
            throw new BadRequest("Tool calls are not supported.");
        if (Get(body, "n") is JsonValue n && n.TryGetValue<double>(out var choices) && choices > 1)
            throw new BadRequest("Only one choice is supported.");
        var format = Get(body, "response_format");
        var type = Text(Get(format, "type"));
        if (type is not (null or "text" or "json_object" or "json_schema"))
            throw new BadRequest("Only the text, json_object and json_schema response formats are supported.");
        var schema = type != "json_schema" ? null : Get(Get(format, "json_schema"), "schema") as JsonObject
            ?? throw new BadRequest("A json_schema response format needs its schema.");

        // Each message's text and images, in its own order. Empty text is left out, as some APIs refuse it.
        var instructions = new List<string>();
        var turns = new List<(string Role, List<Part> Said)>();
        var images = 0;
        foreach (var message in messages)
        {
            var said = new List<Part>();
            var text = new StringBuilder();
            var hasImage = false;
            void Say(string? words)
            {
                if (string.IsNullOrEmpty(words)) return;
                text.Append(words);
                said.Add(words);
            }
            switch (Get(message, "content"))
            {
                case null: break;
                case JsonValue value when value.TryGetValue<string>(out var content): Say(content); break;
                case JsonArray parts:
                    foreach (var part in parts)
                        switch (Text(Get(part, "type")))
                        {
                            case "text": Say(Text(Get(part, "text"))); break;
                            case "image_url":
                                var image = Get(part, "image_url");
                                said.Add(Part.Image(await SaveImageAsync(Text(Get(image, "url")) ?? Text(image), folder, images++, ct)));
                                hasImage = true;
                                break;
                            default: throw new BadRequest("Only text and image_url content parts are supported.");
                        }
                    break;
                default: throw new BadRequest("Message content must be a string or a list of parts.");
            }
            var role = Text(Get(message, "role")) ?? "user";
            if (role is "system" or "developer")
            {
                if (hasImage) throw new BadRequest("Put images in user messages.");
                if (text.Length > 0) instructions.Add(text.ToString());
            }
            else if (role.Length > 0 && said.Count > 0) turns.Add((role, said));
        }

        // A single user message is the prompt as it is. A conversation is labelled by speaker.
        List<Part> prompt = turns is [("user", var only)]
            ? only
            : [.. turns.SelectMany(turn => turn.Said.Prepend(char.ToUpperInvariant(turn.Role[0]) + turn.Role[1..] + ":"))];
        var stream = Get(body, "stream") is JsonValue s && s.TryGetValue<bool>(out var on) && on;
        var usage = Get(Get(body, "stream_options"), "include_usage") is JsonValue u && u.TryGetValue<bool>(out var include) && include;
        return new(new Prompt(prompt)
        {
            Instructions = instructions.Count == 0 ? null : string.Join("\n\n", instructions),
            Schema = schema?.ToJsonString()
        }, type is "json_object" or "json_schema", stream, usage);
    }

    static async Task<string> SaveImageAsync(string? url, string folder, int index, CancellationToken ct)
    {
        var match = url == null ? Match.Empty : DataUrl().Match(url);
        if (!match.Success) throw new BadRequest("Send images as PNG, JPEG or WebP data: URLs.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(url![match.Length..]); }
        catch (FormatException) { throw new BadRequest("An image is not valid base64."); }
        var type = match.Groups[1].Value.ToLowerInvariant();
        var path = Path.Combine(folder, $"image-{index + 1}.{(type == "jpeg" ? "jpg" : type)}");
        await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    static object Completion(Result result, string text) => new
    {
        id = Id(result), @object = "chat.completion", created = Created(), model = result.Model,
        choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
        usage = Usage(result),
        herrick = Herrick(result)
    };

    // Besides OpenAI's fields: the connection that answered, the model the settings give it, and every attempt with
    // its status, tokens and cost.
    static object Herrick(Result result) => new
    {
        connection = result.Route.Id, account = result.Route.Account, model = result.Route.Model, attempts = result.Attempts
    };

    // A JSON answer is checked whole, so a streaming client receives it as one chunk.
    static IResult Events(Result result, string text, bool withUsage) => Results.Stream(async body =>
    {
        string id = Id(result), model = result.Model;
        var created = Created();
        var events = new List<object>
        {
            new { id, @object = "chat.completion.chunk", created, model, choices = new[]
                { new { index = 0, delta = (object)new { role = "assistant", content = text }, finish_reason = (string?)null } } },
            new { id, @object = "chat.completion.chunk", created, model, choices = new[]
                { new { index = 0, delta = (object)new { }, finish_reason = (string?)"stop" } } }
        };
        if (withUsage)
            events.Add(new { id, @object = "chat.completion.chunk", created, model, choices = Array.Empty<object>(), usage = Usage(result) });
        foreach (var data in events) await body.WriteAsync(Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(data)}\n\n"));
        await body.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n"));
    }, "text/event-stream");

    // The answer as it is written. Nothing is sent before its first piece, so a prompt no connection can answer still
    // gets an error status. A connection that fails after that ends the stream with an error chunk instead. Chunks
    // name the model herrick-ai, as the connection is known only at the end, in the herrick object.
    static async Task StreamAsync(HttpResponse response, ResultStream answer, bool withUsage, CancellationToken ct)
    {
        await using var pieces = answer.GetAsyncEnumerator(ct);
        var more = await pieces.MoveNextAsync();
        var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
        var created = Created();
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";

        async Task SendAsync(object data)
        {
            await response.WriteAsync($"data: {JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}\n\n", ct);
            await response.Body.FlushAsync(ct);
        }
        object Choices(object delta, string? finish) => new[] { new { index = 0, delta, finish_reason = finish } };

        try
        {
            for (var first = true; more; first = false, more = await pieces.MoveNextAsync())
                await SendAsync(new { id, @object = "chat.completion.chunk", created, model = ModelId, choices = Choices(
                    first ? new { role = "assistant", content = pieces.Current } : (object)new { content = pieces.Current },
                    null) });
        }
        catch (UnavailableException e)
        {
            await SendAsync(ErrorBody("The answer stopped partway: " + e.Message, "failed", e.Attempts));
            return;
        }
        var result = answer.Result;
        await SendAsync(new { id, @object = "chat.completion.chunk", created, model = ModelId, choices = Choices(new { }, "stop"),
            herrick = Herrick(result) });
        if (withUsage)
            await SendAsync(new { id, @object = "chat.completion.chunk", created, model = ModelId,
                choices = Array.Empty<object>(), usage = Usage(result) });
        await response.WriteAsync("data: [DONE]\n\n", ct);
    }

    static object? Usage(Result result) => result.Usage is { InputTokens: { } input, OutputTokens: { } output }
        ? new { prompt_tokens = input, completion_tokens = output, total_tokens = input + output }
        : null;

    static string Id(Result result) => "chatcmpl-" + result.Attempts[^1].RequestId;
    static long Created() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static string JsonOrText(Result result)
    {
        try { return result.AsJson(); }
        catch (JsonException) { return result.Text; }
    }

    static IResult Error(int status, string message, string type, IReadOnlyList<Attempt>? attempts = null) =>
        Results.Json(ErrorBody(message, type, attempts), statusCode: status);

    // OpenAI's error object, then every attempt, when there were any.
    static object ErrorBody(string message, string type, IReadOnlyList<Attempt>? attempts)
    {
        var error = new { message, type, code = (string?)null };
        return attempts == null ? new { error } : new { error, herrick = new { attempts } };
    }

    // The name an app gives itself, kept short and printable for the dashboard.
    static string? App(HttpRequest request) =>
        request.Headers["X-Herrick-App"].ToString().Trim() is { Length: > 0 } name
            ? new string([.. name.Where(c => !char.IsControl(c)).Take(64)])
            : null;

    // Requests come from many tools, so read them leniently: a field of the wrong shape counts as missing.
    static JsonNode? Get(JsonNode? node, string name) => node is JsonObject item ? item[name] : null;
    static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
