using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using SteamWatchTogether.Update;

namespace SteamWatchTogether.Tests;

public class UpdaterTests
{
    private const string ReleaseJson = """
        {
          "tag_name": "v2.2.0", "draft": false, "prerelease": false, "body": "## Yenilikler\n- Otomatik güncelleme",
          "assets": [
            { "name": "WatchTogether-v2.2.0-Mac-AppleSilicon.zip", "size": 10, "browser_download_url": "https://x/arm.zip" },
            { "name": "WatchTogether-v2.2.0-Mac-Intel.zip", "size": 11, "browser_download_url": "https://x/intel.zip" },
            { "name": "WatchTogether-v2.2.0-Windows.zip", "size": 12, "browser_download_url": "https://x/win.zip" }
          ]
        }
        """;

    [Theory]
    [InlineData("v2.1.3", "2.1.3")]
    [InlineData("2.1", "2.1.0")]
    [InlineData("v3.0.0-beta", "3.0.0")]
    public void Tags_parse_to_versions(string tag, string expected)
        => Assert.Equal(Version.Parse(expected), Updater.ParseTag(tag));

    [Fact]
    public void Newer_release_picks_the_asset_for_each_platform()
    {
        var cur = new Version(2, 1, 3, 0);
        Assert.Equal("https://x/win.zip", Updater.Parse(ReleaseJson, cur, Updater.AssetSuffix(true, false, Architecture.X64)!)!.DownloadUrl);
        Assert.Equal("https://x/arm.zip", Updater.Parse(ReleaseJson, cur, Updater.AssetSuffix(false, true, Architecture.Arm64)!)!.DownloadUrl);
        var intel = Updater.Parse(ReleaseJson, cur, Updater.AssetSuffix(false, true, Architecture.X64)!)!;
        Assert.Equal("https://x/intel.zip", intel.DownloadUrl);
        Assert.Equal(11, intel.Size);
        Assert.Equal(new Version(2, 2, 0), intel.Version);
    }

    [Fact]
    public void Same_or_older_release_is_not_an_update()
    {
        Assert.Null(Updater.Parse(ReleaseJson, new Version(2, 2, 0, 0), "-Windows.zip"));
        Assert.Null(Updater.Parse(ReleaseJson, new Version(2, 3, 0), "-Windows.zip"));
        Assert.Null(Updater.Parse(ReleaseJson.Replace("\"prerelease\": false", "\"prerelease\": true"), new Version(2, 1, 3), "-Windows.zip"));
    }

    [Fact]
    public void Dev_build_folder_is_not_self_updated()
        => Assert.NotNull(Updater.CannotInstallReason(AppContext.BaseDirectory));

    [Fact]
    public void Mac_script_has_unix_line_endings_and_quotes_paths()
    {
        var s = Updater.MacScript(42, "/tmp/yeni/Watch Together.app", "/Applications/Ece'nin Watch Together.app", "/tmp/u.log");
        Assert.DoesNotContain("\r", s);
        Assert.StartsWith("#!/bin/bash\n", s);
        Assert.Contains("APP='/Applications/Ece'\\''nin Watch Together.app'", s);
        Assert.Contains("kill -0 42", s);
    }

    [Fact]
    public async Task Windows_install_replaces_files_after_app_exits()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Path.GetTempPath(), "swt-upd-test-" + Guid.NewGuid().ToString("N")[..8], "Masaüstü 'test'");
        string app = Path.Combine(root, "WatchTogether", "SteamWatchTogether");
        Directory.CreateDirectory(Path.Combine(app, "libvlc"));
        // Yeniden başlatılan "uygulama" zararsız bir komut: whoami.exe kopyası.
        string dummyExe = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        File.Copy(dummyExe, Path.Combine(app, Updater.WinExe));
        File.WriteAllText(Path.Combine(app, "surum.txt"), "eski");
        File.WriteAllText(Path.Combine(app, "libvlc", "eklenti.txt"), "eski");
        File.WriteAllText(Path.Combine(root, "WatchTogether", "Baslat.bat"), "eski");

        // Yeni sürüm zip'i (build.ps1 ile aynı düzen)
        string src = Path.Combine(root, "..", "kaynak", "WatchTogether");
        Directory.CreateDirectory(Path.Combine(src, "SteamWatchTogether", "libvlc"));
        File.Copy(dummyExe, Path.Combine(src, "SteamWatchTogether", Updater.WinExe));
        File.WriteAllText(Path.Combine(src, "SteamWatchTogether", "surum.txt"), "yeni");
        File.WriteAllText(Path.Combine(src, "SteamWatchTogether", "libvlc", "eklenti.txt"), "yeni");
        File.WriteAllText(Path.Combine(src, "Baslat.bat"), "yeni");
        string zipDir = Path.Combine(root, "..", "indir");
        Directory.CreateDirectory(zipDir);
        string zip = Path.Combine(zipDir, "WatchTogether-v9.9.9-Windows.zip");
        ZipFile.CreateFromDirectory(src, zip, CompressionLevel.Fastest, includeBaseDirectory: true);

        // Kapanmasını beklenecek "eski uygulama": birkaç saniye çalışan bir süreç; dosyayı da kilitli tutsun.
        var holder = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"$f=[IO.File]::Open('" + Path.Combine(app, "surum.txt").Replace("'", "''") + "','Open','Read','None'); Start-Sleep 3; $f.Close()\"") { CreateNoWindow = true, UseShellExecute = false })!;
        await Task.Delay(1500);
        Updater.StartInstall(zip, app, holder.Id);
        await Task.Delay(500);
        Assert.Equal("eski", ReadShared(Path.Combine(app, "surum.txt")) ?? "eski"); // henüz değişmemeli

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(40) && ReadShared(Path.Combine(app, "surum.txt")) != "yeni") await Task.Delay(300);
        Assert.True(holder.HasExited);
        Assert.Equal("yeni", ReadShared(Path.Combine(app, "surum.txt")));
        Assert.Equal("yeni", File.ReadAllText(Path.Combine(app, "libvlc", "eklenti.txt")));
        while (sw.Elapsed < TimeSpan.FromSeconds(45) && File.ReadAllText(Path.Combine(root, "WatchTogether", "Baslat.bat")) != "yeni") await Task.Delay(300);
        Assert.Equal("yeni", File.ReadAllText(Path.Combine(root, "WatchTogether", "Baslat.bat")));
    }

    private static string? ReadShared(string path)
    {
        try { using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return new StreamReader(fs).ReadToEnd(); }
        catch (IOException) { return null; }
    }
}
