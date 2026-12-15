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
    sealed record Spending(string Connection, decimal SpentThisMonth);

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
        // Fresh readings for apps, in the order tried, of the app's own connections when it sends its ai.json. Free
        // checks over a minute old run first, or all of them with refresh.
        app.MapGet("/api/connections", async (HttpContext context, Gateway gateway, UsageDb db, bool? refresh,
            CancellationToken ct) =>
        {
            HerrickAI client;
            try { client = gateway.For(context.Request); }
            catch (JsonException e)
            {
                return Results.BadRequest(new { error = new { message = "The app's ai.json: " + e.Message } });
            }
            return Results.Ok((await client.GetAvailabilityAsync(refresh == true, ct)).Select(c => Connection(c, db)));
        });
        // What a connection spent this month in all, as its billing shows it, such as with another computer's use. The
        // readings are checked again, so the dashboard shows at once whether the budget is spent.
        app.MapPost("/api/spending", async (Spending spending, Gateway gateway, UsageDb db, Poller poller, CancellationToken ct) =>
        {
            // A misspelled connection would quietly count for nothing, so only a configured one is accepted.
            var connections = await gateway.Client.GetAvailabilityAsync(ct: ct);
            if (spending.SpentThisMonth < 0 || !connections.Any(c => c.Route.Id == spending.Connection))
                return Results.BadRequest(new { error = new {
                    message = "Name a configured connection, such as azureFoundry-api, and what it spent this month in dollars." } });
            db.SetSpentThisMonth(spending.Connection, spending.SpentThisMonth);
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
        id = c.Route.Id, c.Route.Provider, c.Route.Mode, c.Route.Model, c.Route.Effort, c.Route.PayAsYouGo,
        c.Route.AllowPayAsYouGo, c.Route.ReservePercent, c.Route.Price, c.Status, c.RetryAt, c.CheckedAt, c.Limits,
        c.Route.MonthlyBudget, spentThisMonth = db.SpentThisMonth(c.Route.Id)
    };

    static string Page()
    {
        using var stream = typeof(DashboardEndpoints).Assembly.GetManifestResourceStream("dashboard.html")
            ?? throw new InvalidOperationException("The dashboard page is missing from the build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
