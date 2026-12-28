using Herrick.AI.Desktop.Data;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// The dashboard page and the data it shows, a check of the allowances right away, and for an app, each of its
/// connections with what it has left and its budget.
/// </summary>
static class DashboardEndpoints
{
    public static void MapDashboard(this WebApplication app)
    {
        MapFile(app, "/", "dashboard.html", "text/html");
        MapFile(app, "/herrick.css", "herrick.css", "text/css");
        MapFile(app, "/favicon.svg", "favicon.svg", "image/svg+xml");
        app.MapGet("/api/dashboard", (UsageDb db, Poller poller, Updates updates, int? days) =>
            Dashboard(db, poller, updates, days ?? 7));
        app.MapPost("/api/check", async (Poller poller, CancellationToken ct) =>
        {
            await poller.CheckAsync(refresh: true, ct);
            return Results.NoContent();
        });
        // Fresh readings of the app's connections, in the order tried. Free checks over a minute old run first, or all of
        // them with refresh.
        app.MapGet("/api/connections", async (HttpContext context, Gateway gateway, UsageDb db, bool? refresh,
            CancellationToken ct) =>
        {
            HerrickAI client;
            try { client = gateway.For(context.Request); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = new { message = e.Message } }); }
            return Results.Ok((await client.GetAvailabilityAsync(refresh == true, ct)).Select(c => Connection(c, db)));
        });
    }

    // One day is shown by the hour, longer periods by the day, each starting at a local hour or midnight.
    static IResult Dashboard(UsageDb db, Poller poller, Updates updates, int days)
    {
        days = Math.Clamp(days, 1, 365);
        var hourly = days == 1;
        var now = DateTime.Now;
        var since = new DateTimeOffset(hourly ? now.Date.AddHours(now.Hour - 23) : now.Date.AddDays(1 - days)).ToUniversalTime();
        return Results.Json(new
        {
            version = updates.Version, // such as 2.0.12; null for a copy run from a build
            days, hourly, since,
            checkedAt = poller.CheckedAt,
            error = db.Error ?? poller.Error,
            connections = poller.Latest.Select(c => Connection(c, db)),
            usage = db.Usage(since),
            apps = db.Apps(since),
            answers = db.Answers(since, hourly),
            allowance = db.Allowance(since, hourly)
        });
    }

    static object Connection(Availability c, UsageDb db) => new
    {
        id = c.Route.Id, c.Route.Home, c.Route.Provider, c.Route.Mode, c.Route.Model, c.Route.Effort, c.Route.PayAsYouGo,
        c.Route.AllowPayAsYouGo, c.Route.ReservePercent, c.Route.Price, c.Status, c.RetryAt, c.CheckedAt, c.Limits,
        c.Resets, c.Route.MonthlyBudget, spentThisMonth = db.SpentThisMonth(c.Route),
        // A budget month runs from local midnight on its budgetResetsOn day to the same time a month later.
        budgetResetsOn = c.Route.MonthlyBudget == null ? (int?)null : c.Route.BudgetResetsOn,
        budgetMonthStart = c.Route.MonthlyBudget == null ? (DateTimeOffset?)null : c.Route.BudgetMonthStart(),
        c.BudgetResetsAt
    };

    // The page and what it's made of come from inside the app. The browser keeps none of it, as an update can change it.
    static void MapFile(WebApplication app, string path, string name, string type)
    {
        using var stream = typeof(DashboardEndpoints).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is missing from the build.");
        using var reader = new StreamReader(stream);
        var content = reader.ReadToEnd();
        app.MapGet(path, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'self'; script-src 'unsafe-inline'; style-src 'self' 'unsafe-inline'";
            return Results.Content(content, $"{type}; charset=utf-8");
        });
    }
}
