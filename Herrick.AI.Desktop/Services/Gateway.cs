using Herrick.AI.Desktop.Data;

namespace Herrick.AI.Desktop.Services;

/// <summary>The app's one HerrickAI client, built from ai.json. Every attempt it makes is saved to the database.</summary>
sealed class Gateway(string settingsPath, UsageDb db)
{
    public string SettingsPath => settingsPath;
    public HerrickAI Client { get; private set; } = Create(settingsPath, db);

    /// <summary>Applies an edited ai.json. When the file is invalid, it throws and the current client stays.</summary>
    public void Reload() => Client = Create(settingsPath, db);

    static HerrickAI Create(string path, UsageDb db) => new(Settings.Load(path)) { OnAttempt = db.SaveAttempt };
}
