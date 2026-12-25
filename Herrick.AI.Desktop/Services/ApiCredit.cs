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
    /// Null for a plan without a credit, or when there's no Admin API key for its organization, in
    /// HERRICK_AI_CLAUDE_ADMIN_KEY for the usual account and HERRICK_AI_CLAUDE_ADMIN_KEY_WORK for the one called work.
    /// </summary>
    public static async Task<ApiCredit?> Read(ClaudeAccount account)
    {
        var name = "HERRICK_AI_CLAUDE_ADMIN_KEY" + (account.Home == null ? "" : $"_{account.Name.ToUpperInvariant().Replace('-', '_')}");
        // One that was just set is found without restarting the app.
        var key = Environment.GetEnvironmentVariable(name) ??
            Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);
        var login = account.Login;
        // https://platform.claude.com/docs/en/about-claude/api-credits-for-subscribers
        var amount = login?.Plan switch { "Max" => 100, "Ultra" => 200, _ => 0 };
        if (string.IsNullOrWhiteSpace(key) || amount == 0 || login?.PlanBegan is not { } began)
        {
            return null;
        }
        var months = (DateTimeOffset.UtcNow.Year - began.Year) * 12 + DateTimeOffset.UtcNow.Month - began.Month;
        if (began.AddMonths(months) > DateTimeOffset.UtcNow)
        {
            months--;
        }
        var credit = new ApiCredit(amount, 0, began.AddMonths(months), began.AddMonths(months + 1));

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/organizations/analytics/cost" +
            $"?group_by[]=product&limit=1000&starting_at={credit.BudgetMonthStart.UtcDateTime:s}Z");
        request.Headers.Add("x-api-key", key.Trim());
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
}
