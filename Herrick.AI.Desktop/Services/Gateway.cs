using Herrick.AI.Desktop.Data;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// The app's one HerrickAI client, built from ai.json. Every attempt it makes is saved to the database with the app
/// that asked, and monthly budgets count what the database recorded.
/// </summary>
sealed class Gateway(string settingsPath, UsageDb db)
{
    /// <summary>The app whose request is being answered, from its X-Herrick-App header.</summary>
    public static readonly AsyncLocal<string?> App = new();

    public string SettingsPath => settingsPath;
    public HerrickAI Client { get; private set; } = Create(settingsPath, db);

    /// <summary>Applies an edited ai.json. When the file is invalid, it throws and the current client stays.</summary>
    public void Reload() => Client = Create(settingsPath, db);

    static HerrickAI Create(string path, UsageDb db) => new(Settings.Load(path))
    {
        OnAttempt = attempt => db.SaveAttempt(attempt, App.Value),
        SpentThisMonth = route => db.SpentThisMonth(route.Id)
    };
}
