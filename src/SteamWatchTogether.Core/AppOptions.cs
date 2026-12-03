using SteamWatchTogether.Sync;

namespace SteamWatchTogether;

public sealed class AppOptions
{
    public bool NoSteam { get; set; }
    public ulong? ConnectLobby { get; set; }
    public int? LanHostPort { get; set; }
    public string? LanJoin { get; set; }
    public string? Name { get; set; }
    public int? AutomationPort { get; set; }
    public string? SettingsFile { get; set; }
    public string? PlayUrl { get; set; }

    public static AppOptions Parse(string[] args)
    {
        var o = new AppOptions { ConnectLobby = SteamService.ParseConnectLobby(args) };
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a.ToLowerInvariant())
            {
                case "--no-steam": o.NoSteam = true; break;
                case "--lan-host": o.LanHostPort = int.TryParse(i + 1 < args.Length ? args[i + 1] : "", out _) ? int.Parse(Next()!) : 27515; break;
                case "--lan-join": o.LanJoin = Next(); break;
                case "--name": o.Name = Next(); break;
                case "--automation-port": o.AutomationPort = int.Parse(Next() ?? "0"); break;
                case "--settings": o.SettingsFile = Next(); break;
                case "--play": o.PlayUrl = Next(); break;
            }
        }
        return o;
    }
}

public static class AppLog
{
    public static string LogDir => Iptv.ProfileStore.DataDir;

    public static void Crash(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(Path.Combine(LogDir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
    }
}
