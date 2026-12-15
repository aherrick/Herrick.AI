using Herrick.AI.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Velopack;

namespace Herrick.AI.Desktop;

static class Program
{
    /// <summary>Starts the local server and the tray icon. Launching it again opens the dashboard instead.</summary>
    [STAThread]
    static int Main(string[] args)
    {
        // First, as Velopack requires: the installer runs the app to install, update and uninstall it, and a downloaded
        // update is installed here. Uninstalling takes the app out of Start with Windows. Your data folder stays.
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => { if (StartWithWindows.IsOn) StartWithWindows.Set(false); })
            .Run();
        ApplicationConfiguration.Initialize();
        WebApplication app;
        try { app = Server.Build(args); }
        catch (Exception e) { return Fail(e); }

        var options = app.Services.GetRequiredService<DesktopOptions>();
        using var instance = new Mutex(true, @"Local\Herrick.AI.Desktop", out var first);
        if (!first)
        {
            Shell.Open(options.Url);
            return 0;
        }

        try { app.Start(); }
        catch (Exception e) { return Fail(e); }
        if (options.Tray)
            Application.Run(new Tray(options, app.Services.GetRequiredService<Gateway>(),
                app.Services.GetRequiredService<Poller>(), app.Services.GetRequiredService<Updates>()));
        else
            app.WaitForShutdown();
        app.StopAsync().GetAwaiter().GetResult();
        return 0;
    }

    // Startup has no window to report to, so a bad ai.json or a taken port is shown in a message box.
    static int Fail(Exception e)
    {
        MessageBox.Show($"Herrick.AI could not start.\n\n{e.Message}", "Herrick.AI", MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        return 1;
    }
}
