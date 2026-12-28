using Herrick.AI.Desktop.Data;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// What the page's Sessions view shows: the coding sessions on this PC, what's left on the plans they use, and a button's
/// worth each of "open it again", "I'm done with it" and "keep it at the top".
/// </summary>
static class SessionEndpoints
{
    public static void MapSessions(this WebApplication app)
    {
        app.MapGet("/api/sessions", (UsageDb db, int? days) =>
        {
            var pinned = db.PinnedSessions();
            // All of them, unless it's for a number of days.
            var (sessions, unreadable) = Sessions.Since(days is { } last
                ? DateTimeOffset.UtcNow.AddDays(-Math.Clamp(last, 1, 365)) : DateTimeOffset.UnixEpoch, pinned);
            var done = db.DoneSessions();
            // One that was gone on with since you were done with it isn't done any more.
            var isDone = sessions.ToLookup(s => done.GetValueOrDefault(s.Id) > s.LastActive);
            return Results.Json(new
            {
                sessions, unreadable, Sessions.RestartedAt, pinned, done = isDone[true].Select(s => s.Id),
                unfinished = isDone[false].Where(IsUnfinished).Select(s => s.Id)
            });
        });
        app.MapGet("/api/plans", async (Plans plans, bool? refresh) =>
        {
            var (latest, checkedAt) = await plans.Read(refresh == true);
            return Results.Json(new { plans = latest, checkedAt });
        });
        // On its own Claude account, or on another one that it then moves to.
        app.MapPost("/api/sessions/{id}/open", async (string id, string? account) =>
        {
            var session = Sessions.Since(DateTimeOffset.UtcNow, id).Sessions.FirstOrDefault(s => s.Id == id);
            var problem = session == null ? "That session isn't there any more." : await VsCode.Open(session, account);
            return problem == null ? Results.NoContent() : Results.BadRequest(new { error = new { message = problem } });
        });
        // The ids of one session or many, in the body.
        app.MapPost("/api/sessions/done", (UsageDb db, string[] ids, bool on) =>
        {
            db.SaveDone(ids, on);
            return Results.NoContent();
        });
        app.MapPost("/api/sessions/{id}/pin", (UsageDb db, string id, bool on) =>
        {
            db.SavePin(id, on);
            return Results.NoContent();
        });
    }

    // Whether it was left partway or needs you. Whatever was in use in the 12 hours before the last restart counts too,
    // however it ended, until it's gone on with. Only opening it isn't enough.
    static bool IsUnfinished(Session session)
    {
        var before = Sessions.RestartedAt - session.LastActive;
        return session.Status is "waiting" or "cut off" or "limit" or "error" ||
            (before > TimeSpan.Zero && before < TimeSpan.FromHours(12));
    }
}
