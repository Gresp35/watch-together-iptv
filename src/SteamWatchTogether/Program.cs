using Avalonia;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether;

internal static class Program
{
    public static AppOptions Options { get; private set; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        // macOS'te Finder'dan açılınca çalışma klasörü "/" olur; Steam steam_appid.txt'yi buradan okur.
        try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); } catch { }
        Environment.SetEnvironmentVariable("SteamAppId", SteamService.AppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", SteamService.AppId.ToString());

        Options = AppOptions.Parse(args);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Crash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { AppLog.Crash(e.Exception); e.SetObserved(); };

        if (!Options.NoSteam) SteamService.TryInit();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex) { AppLog.Crash(ex); throw; }
        finally { SteamService.Shutdown(); }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new MacOSPlatformOptions { DisableDefaultApplicationMenuItems = false })
            .LogToTrace();
}
