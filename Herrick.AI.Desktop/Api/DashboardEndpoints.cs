using Herrick.AI.Desktop.Data;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>The dashboard page, the data it shows, and a button's worth of "check allowances now".</summary>
static class DashboardEndpoints
{
    public static void MapDashboard(this WebApplication app)
    {
        var page = Page();
        app.MapGet("/", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'";
            return Results.Content(page, "text/html; charset=utf-8");
        });
        app.MapGet("/api/dashboard", (UsageDb db, Poller poller, int? days) => Dashboard(db, poller, days ?? 7));
        app.MapPost("/api/check", async (Poller poller, CancellationToken ct) =>
        {
            await poller.CheckAsync(ct);
            return Results.NoContent();
        });
    }

    // One day is shown by the hour, longer periods by the day, each starting at a local hour or midnight.
    static IResult Dashboard(UsageDb db, Poller poller, int days)
    {
        days = Math.Clamp(days, 1, 365);
        var hourly = days == 1;
        var now = DateTime.Now;
        var since = new DateTimeOffset(hourly ? now.Date.AddHours(now.Hour - 23) : now.Date.AddDays(1 - days)).ToUniversalTime();
        return Results.Json(new
        {
            days, hourly, since,
            checkedAt = poller.CheckedAt,
            error = db.Error ?? poller.Error,
            connections = poller.Latest.Select(c => new
            {
                id = c.Route.Id, c.Route.Model, c.Route.Metered, c.Status, c.RetryAt, c.CheckedAt, c.Limits
            }),
            prompts = db.CountPrompts(since),
            usage = db.Usage(since),
            answers = db.Answers(since, hourly),
            allowance = db.Allowance(since, hourly)
        });
    }

    static string Page()
    {
        using var stream = typeof(DashboardEndpoints).Assembly.GetManifestResourceStream("dashboard.html")
            ?? throw new InvalidOperationException("The dashboard page is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
