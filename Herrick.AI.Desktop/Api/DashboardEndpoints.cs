using System.Text.Json;
using Herrick.AI.Desktop.Data;
using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Api;

/// <summary>
/// The dashboard page and the data it shows, a button's worth of "check allowances now", and for apps, every
/// connection with what it has left and its budget.
/// </summary>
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
        app.MapGet("/api/dashboard", (UsageDb db, Poller poller, Updates updates, int? days) =>
            Dashboard(db, poller, updates, days ?? 7));
        app.MapPost("/api/check", async (Poller poller, CancellationToken ct) =>
        {
            await poller.CheckAsync(ct);
            return Results.NoContent();
        });
        // Fresh readings for apps, in the order tried, of the app's own connections when it sends its ai.json. Free
        // checks over a minute old run first, or all of them with refresh.
        app.MapGet("/api/connections", async (HttpContext context, Gateway gateway, UsageDb db, bool? refresh,
            CancellationToken ct) =>
        {
            HerrickAI client;
            try { client = gateway.For(context.Request); }
            // Settings that read as JSON but can't be used, such as an AI with neither cli nor api, are the app's to fix.
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                return Results.BadRequest(new { error = new { message = "The app's ai.json: " + e.Message } });
            }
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
            prompts = db.CountPrompts(since),
            usage = db.Usage(since),
            apps = db.Apps(since),
            answers = db.Answers(since, hourly),
            allowance = db.Allowance(since, hourly)
        });
    }

    static object Connection(Availability c, UsageDb db) => new
    {
        id = c.Route.Id, c.Route.Account, c.Route.Provider, c.Route.Mode, c.Route.Model, c.Route.Effort, c.Route.PayAsYouGo,
        c.Route.AllowPayAsYouGo, c.Route.ReservePercent, c.Route.Price, c.Status, c.RetryAt, c.CheckedAt, c.Limits,
        c.Route.MonthlyBudget, spentThisMonth = db.SpentThisMonth(c.Route),
        // A budget month runs from local midnight on its budgetResetsOn day to the same time a month later.
        budgetResetsOn = c.Route.MonthlyBudget == null ? (int?)null : c.Route.BudgetResetsOn,
        budgetMonthStart = c.Route.MonthlyBudget == null ? (DateTimeOffset?)null : c.Route.BudgetMonthStart(),
        c.BudgetResetsAt
    };

    static string Page()
    {
        using var stream = typeof(DashboardEndpoints).Assembly.GetManifestResourceStream("dashboard.html")
            ?? throw new InvalidOperationException("The dashboard page is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
