using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// What the page's Sessions view shows: the coding sessions on this PC, what's left on the plans they use, and a button's
/// worth of "open it again".
/// </summary>
static class SessionEndpoints
{
    public static void MapSessions(this WebApplication app)
    {
        app.MapGet("/api/sessions", (int? days) =>
        {
            var (sessions, unreadable) = Sessions.Since(DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 365)));
            return Results.Json(new { sessions, unreadable, Sessions.RestartedAt });
        });
        app.MapGet("/api/plans", async (Plans plans, bool? refresh) =>
        {
            var (latest, checkedAt) = await plans.Read(refresh == true);
            return Results.Json(new { plans = latest, checkedAt });
        });
        app.MapPost("/api/sessions/{id}/open", async (string id) =>
        {
            var problem = Sessions.Since(DateTimeOffset.UtcNow.AddDays(-365)).Sessions.FirstOrDefault(s => s.Id == id)
                is { } session ? await VsCode.Open(session) : "That session isn't there any more.";
            return problem == null ? Results.NoContent() : Results.BadRequest(new { error = new { message = problem } });
        });
    }
}
