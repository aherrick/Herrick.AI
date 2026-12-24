using Herrick.AI.Desktop.Data;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// What the page's Sessions view shows: the coding sessions on this PC, what's left on the plans they use, and a button's
/// worth each of "open it again" and "I'm done with it".
/// </summary>
static class SessionEndpoints
{
    public static void MapSessions(this WebApplication app)
    {
        app.MapGet("/api/sessions", (UsageDb db, int? days) =>
        {
            var (sessions, unreadable) = Sessions.Since(DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 365)));
            var done = db.DoneSessions();
            return Results.Json(new
            {
                sessions, unreadable, Sessions.RestartedAt,
                // One that was gone on with since then isn't done any more.
                done = sessions.Where(s => done.GetValueOrDefault(s.Id) > s.LastActive).Select(s => s.Id)
            });
        });
        app.MapGet("/api/plans", async (Plans plans, bool? refresh) =>
        {
            var (latest, checkedAt) = await plans.Read(refresh == true);
            return Results.Json(new { plans = latest, checkedAt });
        });
        app.MapPost("/api/sessions/{id}/open", async (UsageDb db, string id) =>
        {
            var session = Sessions.Since(DateTimeOffset.UtcNow.AddDays(-365)).Sessions.FirstOrDefault(s => s.Id == id);
            var problem = session == null ? "That session isn't there any more." : await VsCode.Open(session);
            // Opening one is enough to take it off the list of what a restart left behind. Copilot and Codex don't record
            // that a session was opened.
            if (problem == null && session?.LastActive < Sessions.RestartedAt)
            {
                db.SaveDone(id);
            }
            return problem == null ? Results.NoContent() : Results.BadRequest(new { error = new { message = problem } });
        });
        app.MapPost("/api/sessions/{id}/done", (UsageDb db, string id) =>
        {
            db.SaveDone(id);
            return Results.NoContent();
        });
    }
}
