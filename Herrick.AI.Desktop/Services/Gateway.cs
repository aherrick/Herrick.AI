using System.Collections.Concurrent;
using System.Text.Json;
using Herrick.AI.Desktop.Data;
using Microsoft.AspNetCore.Http;

namespace Herrick.AI.Desktop.Services;

/// <summary>
/// The HerrickAI clients: one from the Desktop's ai.json, for apps that send no settings, and one for each app's own
/// ai.json, made from it, so every client shares what it learns about a connection set up the same way. Every attempt
/// is saved to the database with the app that asked, and a monthly budget counts what the database recorded for its
/// connection, whichever app spent it. The Desktop's ai.json applies as soon as it is saved.
/// </summary>
sealed class Gateway : IDisposable
{
    /// <summary>The app whose request is being answered, from its X-Herrick-App header.</summary>
    public static readonly AsyncLocal<string?> App = new();

    readonly ConcurrentDictionary<string, HerrickAI> apps = new();
    readonly FileSystemWatcher watcher;
    readonly System.Threading.Timer quiet;
    readonly Lock applying = new();
    // ai.json as last read, whether it applied or not, and how many reads in a row failed.
    string read;
    int failedReads;

    public Gateway(string settingsPath, UsageDb db)
    {
        SettingsPath = settingsPath;
        read = File.ReadAllText(settingsPath);
        Client = new HerrickAI(Settings.Parse(read))
        {
            OnAttempt = attempt => db.SaveAttempt(attempt, App.Value),
            SpentThisMonth = db.SpentThisMonth
        };
        // An editor saves in a few steps, so the file is read once it has been quiet for half a second.
        quiet = new System.Threading.Timer(_ => Apply());
        watcher = new FileSystemWatcher(Path.GetDirectoryName(settingsPath)!, Path.GetFileName(settingsPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        watcher.Changed += (_, _) => WaitForQuiet();
        watcher.Created += (_, _) => WaitForQuiet();
        watcher.Renamed += (_, _) => WaitForQuiet();
        watcher.EnableRaisingEvents = true;
    }

    public string SettingsPath { get; }
    /// <summary>The client for the Desktop's own ai.json.</summary>
    public HerrickAI Client { get; private set; }

    /// <summary>Raised after ai.json is saved and read: with null when it applied, or with why it didn't.</summary>
    public event Action<Exception?>? SettingsSaved;

    /// <summary>
    /// The client for the ai.json a request carries, as one line of JSON in its X-Herrick-Settings header, or the
    /// Desktop's own when it carries none.
    /// </summary>
    /// <exception cref="ArgumentException">The app's ai.json can't be used. The message says why.</exception>
    public HerrickAI For(HttpRequest request)
    {
        if (request.Headers["X-Herrick-Settings"].ToString() is not { Length: > 0 } json) return Client;
        // An app sends the same settings every time, so each version is read once. One that keeps changing them can't
        // fill the memory with clients.
        if (apps.Count > 100) apps.Clear();
        try { return apps.GetOrAdd(json, settings => Client.With(Settings.Parse(settings))); }
        // It isn't valid settings, or it is and they can't be used, such as an AI with neither cli nor api.
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            throw new ArgumentException("The app's ai.json: " + e.Message, e);
        }
    }

    void WaitForQuiet() => quiet.Change(500, Timeout.Infinite);

    // Applies the saved ai.json, keeping what was learned about the connections still set up the same way. A file with
    // a mistake changes nothing: the last good settings stay. Nothing here may throw, as no one would catch it.
    void Apply()
    {
        lock (applying)
        {
            string text;
            try { text = File.ReadAllText(SettingsPath); }
            catch (Exception e)
            {
                // The editor may still be writing or replacing it, so it tries again for a few seconds.
                if (++failedReads < 10) WaitForQuiet();
                else Saved(e);
                return;
            }
            failedReads = 0;
            if (text == read) return;
            read = text;
            try { Client = Client.With(Settings.Parse(text)); }
            catch (Exception e)
            {
                Saved(e);
                return;
            }
            Saved(null);
        }
    }

    void Saved(Exception? error)
    {
        failedReads = 0;
        // A listener that fails, such as the tray while the app closes, mustn't take the app down.
        try { SettingsSaved?.Invoke(error); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        watcher.Dispose();
        quiet.Dispose();
    }
}
