using System.Globalization;
using System.Text.Json.Nodes;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// The API credit that a Claude plan includes each month, which goes to the Claude Console organization linked to it, and
/// what was spent there since it renewed. Anthropic only shows what's left on the Console's Billing page. So this works it
/// out from the organization's costs, which are some hours behind.
/// </summary>
/// <param name="Error">Why the costs couldn't be read, if so.</param>
sealed record ApiCredit(decimal MonthlyBudget, decimal SpentThisMonth, DateTimeOffset BudgetMonthStart,
    DateTimeOffset BudgetResetsAt, string? Error = null)
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// Null for a plan without a credit, or when there's no key that can read its organization's costs, in
    /// HERRICK_AI_CLAUDE_ADMIN_KEY for the usual account and HERRICK_AI_CLAUDE_ADMIN_KEY_WORK for the one called work.
    /// </summary>
    public static async Task<ApiCredit?> Read(ClaudeAccount account)
    {
        var key = Variable("HERRICK_AI_CLAUDE_ADMIN_KEY", account);
        var login = account.Login;
        // https://platform.claude.com/docs/en/about-claude/api-credits-for-subscribers
        var amount = login?.Plan switch { "Max" => 100, "Ultra" => 200, _ => 0 };
        if (key == null || amount == 0 || login?.PlanBegan is not { } began)
        {
            return null;
        }
        var credit = ThisMonth(amount, began, Variable("HERRICK_AI_CLAUDE_API_CREDIT", account), DateTimeOffset.UtcNow);
        if (credit.Error != null)
        {
            return credit;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/organizations/analytics/cost" +
            $"?group_by[]=product&limit=1000&starting_at={credit.BudgetMonthStart.UtcDateTime:s}Z");
        request.Headers.Add("x-api-key", key);
        request.Headers.Add("anthropic-version", "2026-10-21");
        request.Headers.Add("anthropic-beta", "analytics-usage-cost-2026-08-24");
        try
        {
            using var response = await Http.SendAsync(request);
            var answer = Sessions.Parse(await response.Content.ReadAsStringAsync());
            if (!response.IsSuccessStatusCode)
            {
                return credit with { Error = (string?)answer?["error"]?["message"] ?? $"HTTP {(int)response.StatusCode}" };
            }
            // In cents. The credit doesn't pay for Claude Code.
            var cents = (answer?["data"] as JsonArray ?? []).Where(row => (string?)row?["group"]?["product"] != "claude_code")
                .Sum(row => decimal.Parse((string?)row?["cost"]?["amount"] ?? "0", CultureInfo.InvariantCulture));
            return credit with { SpentThisMonth = cents / 100 };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return credit with { Error = e.Message };
        }
    }

    /// <summary>The credit's month under way, before anything is spent.</summary>
    /// <param name="amount">What the plan includes each month.</param>
    /// <param name="renews">A day it renewed, from when it goes on each month.</param>
    /// <param name="shown">
    /// What the Billing page shows when that's something else, as after an upgrade, such as "66.50 until 2027-03-09". From
    /// that day on, it's the plan's amount again, and renews on that day of the month.
    /// </param>
    public static ApiCredit ThisMonth(decimal amount, DateTimeOffset renews, string? shown, DateTimeOffset now)
    {
        var first = amount;
        if (shown != null && !(shown.Split(" until ") is [var dollars, var day] &&
            decimal.TryParse(dollars, NumberStyles.Number, CultureInfo.InvariantCulture, out first) &&
            DateTimeOffset.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out renews)))
        {
            return new(amount, 0, now, now, $"HERRICK_AI_CLAUDE_API_CREDIT should be like 66.50 until 2027-03-09, not {shown}");
        }
        // In the same time zone, as the month can differ between two.
        now = now.ToOffset(renews.Offset);
        var months = (now.Year - renews.Year) * 12 + now.Month - renews.Month;
        if (renews.AddMonths(months) > now)
        {
            months--;
        }
        return new(months < 0 ? first : amount, 0, renews.AddMonths(months), renews.AddMonths(months + 1));
    }

    // A variable for this account. One that was just set is found without restarting the app.
    static string? Variable(string name, ClaudeAccount account)
    {
        name += account.Home == null ? "" : $"_{account.Name.ToUpperInvariant().Replace('-', '_')}";
        var value = Environment.GetEnvironmentVariable(name) ??
            Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
