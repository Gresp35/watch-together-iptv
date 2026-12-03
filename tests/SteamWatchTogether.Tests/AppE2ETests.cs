using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Tests.Infra;
using Xunit.Abstractions;

namespace SteamWatchTogether.Tests;

/// <summary>Gerçek .exe'yi başlatan ve test otomasyon portu üzerinden süren uçtan uca testler.</summary>
public sealed class AppInstance : IDisposable
{
    public Process Proc { get; }
    public int Port { get; }
    private TcpClient? _c;
    private StreamReader? _r;
    private StreamWriter? _w;

    public static string ExePath
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("SWT_EXE");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
            var dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir))
            {
                var candidate = Path.Combine(dir, "src", "SteamWatchTogether", "bin", "Debug", "net8.0", "win-x64", "SteamWatchTogether.exe");
                if (File.Exists(candidate)) return candidate;
            }
            throw new FileNotFoundException("SteamWatchTogether.exe bulunamadı");
        }
    }

    public static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    public AppInstance(string args, int? port = null)
    {
        Port = port ?? FreePort();
        Proc = Process.Start(new ProcessStartInfo(ExePath, $"{args} --automation-port {Port}") { UseShellExecute = false })!;
    }

    public async Task ConnectAsync(int timeoutMs = 30000)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                _c = new TcpClient();
                await _c.ConnectAsync(IPAddress.Loopback, Port);
                _r = new StreamReader(_c.GetStream(), Encoding.UTF8);
                _w = new StreamWriter(_c.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                if (await Cmd("ping") == "OK") return;
            }
            catch { _c?.Dispose(); }
            if (Proc.HasExited) throw new InvalidOperationException($"Uygulama kapandı (kod {Proc.ExitCode})");
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Otomasyon portuna bağlanılamadı");
            await Task.Delay(300);
        }
    }

    public async Task<string> Cmd(string line)
    {
        await _w!.WriteLineAsync(line);
        var resp = await _r!.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return resp ?? throw new IOException("bağlantı kapandı");
    }

    public async Task<JsonElement> State() => JsonDocument.Parse(await Cmd("state")).RootElement.Clone();

    public void Dispose()
    {
        try { if (!Proc.HasExited) { _ = Cmd("quit").Wait(3000); Proc.WaitForExit(5000); } } catch { }
        try { if (!Proc.HasExited) Proc.Kill(true); } catch { }
        _c?.Dispose();
    }
}

[Collection("vlc")]
public partial class AppE2ETests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly FakeIptvServer _srv = new();
    private readonly List<string> _tempFiles = new();
    public static readonly string ArtifactDir = Path.Combine(Path.GetTempPath(), "swt-e2e");

    public AppE2ETests(ITestOutputHelper o) { _out = o; Directory.CreateDirectory(ArtifactDir); }
    public void Dispose() { _srv.Dispose(); foreach (var f in _tempFiles) { try { File.Delete(f); } catch { } } }

    private string MakeSettings(ProfileType type)
    {
        var path = Path.Combine(Path.GetTempPath(), $"swt_e2e_{Guid.NewGuid():N}.json");
        _tempFiles.Add(path);
        var s = new AppSettings { LastProfile = "Test", Volume = 0 };
        s.Profiles.Add(type == ProfileType.Xtream
            ? new IptvProfile { Name = "Test", Type = ProfileType.Xtream, Server = _srv.BaseUrl, Username = FakeIptvServer.User, Password = FakeIptvServer.Pass }
            : new IptvProfile { Name = "Test", Type = ProfileType.M3u, M3uSource = $"{_srv.BaseUrl}/list.m3u" });
        new ProfileStore(path).Save(s);
        return path;
    }

    private static async Task<JsonElement> WaitState(AppInstance app, Func<JsonElement, bool> cond, string what, int timeoutMs = 20000)
    {
        var sw = Stopwatch.StartNew();
        JsonElement st = default;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            st = await app.State();
            if (cond(st)) return st;
            await Task.Delay(200);
        }
        throw new TimeoutException($"Zaman aşımı: {what}\nSon durum: {st}");
    }

    private static string PStatus(JsonElement s) => s.GetProperty("player").GetProperty("status").GetString()!;
    private static string? PUrl(JsonElement s) => s.GetProperty("player").GetProperty("url").GetString();
    private static long PPos(JsonElement s) => s.GetProperty("player").GetProperty("pos").GetInt64();

    [Fact]
    public async Task Two_real_app_windows_watch_together_over_lan()
    {
        int lanPort = AppInstance.FreePort();
        using var a = new AppInstance($"--no-steam --name Ali --settings \"{MakeSettings(ProfileType.Xtream)}\"");
        using var b = new AppInstance($"--no-steam --name Veli --settings \"{MakeSettings(ProfileType.M3u)}\"");
        await a.ConnectAsync(); await b.ConnectAsync();

        // 1) IPTV profilleri açılışta otomatik yüklenir (A: Xtream, B: M3U)
        var sa = await WaitState(a, s => s.GetProperty("library").ValueKind == JsonValueKind.Object, "A kütüphane");
        Assert.Equal(3, sa.GetProperty("library").GetProperty("live").GetInt32());
        Assert.Equal(2, sa.GetProperty("library").GetProperty("movies").GetInt32());
        var sb = await WaitState(b, s => s.GetProperty("library").ValueKind == JsonValueKind.Object, "B kütüphane");
        Assert.Equal(2, sb.GetProperty("library").GetProperty("live").GetInt32());

        // 2) A oturum açar, B katılır
        Assert.Equal("OK", await a.Cmd($"lanhost {lanPort}"));
        Assert.Equal("OK", await b.Cmd($"lanjoin 127.0.0.1:{lanPort}"));
        await WaitState(a, s => s.GetProperty("members").GetArrayLength() == 2, "A 2 üye");
        sb = await WaitState(b, s => s.GetProperty("members").GetArrayLength() == 2, "B 2 üye");
        Assert.False(sb.GetProperty("isAuthority").GetBoolean());

        // 3) A kütüphaneden film açar -> ikisi de oynatır
        await a.Cmd("playlib movie 0");
        sa = await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 1500, "A oynatıyor");
        sb = await WaitState(b, s => PStatus(s) == "Playing" && PPos(s) > 1500, "B oynatıyor");
        Assert.Equal(PUrl(sa), PUrl(sb));
        await Task.Delay(3000);
        await Shot(a, "1_A_birlikte_oynatma.png"); await Shot(b, "1_B_birlikte_oynatma.png");

        // 4) B (izleyici) duraklatır -> A da durur
        await b.Cmd("pause");
        await WaitState(a, s => PStatus(s) == "Paused", "A duraklatıldı");
        await WaitState(b, s => PStatus(s) == "Paused", "B duraklatıldı");
        sa = await WaitState(a, s => s.GetProperty("session").GetProperty("LastActionBy").GetString() == "Veli", "A'da 'Veli durdurdu'");
        _out.WriteLine("A nowPlaying: " + sa.GetProperty("nowPlaying"));

        // 5) B 40. saniyeye sarar
        await b.Cmd("seek 40000");
        await WaitState(a, s => Math.Abs(PPos(s) - 40000) < 2000, "A 40s");
        await WaitState(b, s => Math.Abs(PPos(s) - 40000) < 2000, "B 40s");

        // 6) A devam ettirir; 4 sn sonra konumlar yakın
        await a.Cmd("toggle");
        await WaitState(b, s => PStatus(s) == "Playing", "B devam");
        await Task.Delay(4000);
        sa = await a.State(); sb = await b.State();
        _out.WriteLine($"A={PPos(sa)} B={PPos(sb)}");
        Assert.InRange(Math.Abs(PPos(sa) - PPos(sb)), 0, 2000);
        Assert.InRange(PPos(sa), 42_000, 47_000);

        // 7) Sohbet
        await b.Cmd("chat Merhaba Ali, film güzel 🍿");
        await WaitState(a, s => s.GetProperty("chat").EnumerateArray().Any(c => c.GetString() == "Veli: Merhaba Ali, film güzel 🍿"), "A sohbeti aldı");

        // 8) Dizi: A bölüm açar, otomatik sonraki bölüm, B elle sonraki bölüme geçer
        await a.Cmd("playseries 0 0");
        sb = await WaitState(b, s => (PUrl(s) ?? "").EndsWith("/301.avi") && PStatus(s) == "Playing", "B bölüm 1");
        Assert.Equal("S01E02 - İkinci Bölüm", sb.GetProperty("session").GetProperty("NextTitle").GetString());
        await WaitState(b, s => (PUrl(s) ?? "").EndsWith("/302.avi") && PStatus(s) == "Playing", "B otomatik bölüm 2", 30000);
        await WaitState(a, s => (PUrl(s) ?? "").EndsWith("/302.avi"), "A otomatik bölüm 2");
        await b.Cmd("next");
        await WaitState(a, s => (PUrl(s) ?? "").EndsWith("/303.avi"), "A bölüm 3 (B'nin isteği)");
        await Shot(a, "2_A_dizi.png"); await Shot(b, "2_B_dizi.png");

        // 9) Canlı yayın
        await a.Cmd("playlib live 0");
        sb = await WaitState(b, s => (PUrl(s) ?? "").EndsWith("/101.ts") && PStatus(s) == "Playing", "B canlı");
        Assert.Contains("TRT 1 HD", sb.GetProperty("nowPlaying").GetString());

        // 10) Yalnızca yönetici kilidi
        await a.Cmd("hostonly 1");
        await WaitState(b, s => s.GetProperty("session").GetProperty("HostOnly").GetBoolean(), "B kilidi gördü");
        await b.Cmd("pause");
        await Task.Delay(1500);
        Assert.Equal("Playing", PStatus(await a.State()));
        await a.Cmd("hostonly 0");

        // 11) B ayrılır; A tek kalır, B izlemeye kendi başına devam eder
        await b.Cmd("leave");
        await WaitState(a, s => s.GetProperty("members").GetArrayLength() == 1, "A tek kaldı");
        sb = await WaitState(b, s => s.GetProperty("transport").GetString() == "Solo", "B solo");
        await Shot(b, "3_B_ayrildi.png");
    }

    [Fact]
    public async Task Late_joiner_and_host_quitting()
    {
        int lanPort = AppInstance.FreePort();
        using var a = new AppInstance($"--no-steam --name Host --settings \"{MakeSettings(ProfileType.Xtream)}\"");
        await a.ConnectAsync();
        await WaitState(a, s => s.GetProperty("library").ValueKind == JsonValueKind.Object, "kütüphane");
        await a.Cmd($"lanhost {lanPort}");
        await a.Cmd("playlib movie 0");
        await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 8000, "A 8 sn oynattı", 30000);

        using var b = new AppInstance($"--no-steam --name GecGelen --settings \"{MakeSettings(ProfileType.M3u)}\" --lan-join 127.0.0.1:{lanPort}");
        await b.ConnectAsync();
        var sb = await WaitState(b, s => PStatus(s) == "Playing" && PPos(s) > 8000, "geç katılan doğru yerden başladı", 30000);
        var sa = await a.State();
        _out.WriteLine($"A={PPos(sa)} B={PPos(sb)}");
        Assert.InRange(Math.Abs(PPos(sa) - PPos(sb)), 0, 3000);

        // Host uygulamayı kapatır -> izleyici bildirim alır ve kendi başına devam eder
        await a.Cmd("quit");
        a.Proc.WaitForExit(10000);
        sb = await WaitState(b, s => s.GetProperty("transport").GetString() == "Solo", "B solo moda düştü");
        await Task.Delay(1500);
        Assert.Equal("Playing", PStatus(await b.State()));
    }

    [Fact]
    public async Task Ui_smoke_profiles_dialog_fullscreen_and_settings_persist()
    {
        var settings = MakeSettings(ProfileType.Xtream);
        using (var a = new AppInstance($"--no-steam --name UiTest --settings \"{settings}\""))
        {
            await a.ConnectAsync();
            await WaitState(a, s => s.GetProperty("library").ValueKind == JsonValueKind.Object, "kütüphane");
            await a.Cmd("playlib movie 0");
            await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 2000, "oynatma");
            Assert.Equal("OK", await a.Cmd("profiles"));
            await Task.Delay(1200);
            await Shot(a, "5_profil_penceresi.png");
            await a.Cmd("closedialogs");
            await Task.Delay(500);
            await a.Cmd("fullscreen");
            await Task.Delay(1200);
            await Shot(a, "6_tam_ekran.png");
            await a.Cmd("fullscreen");
            Assert.Equal("Playing", PStatus(await a.State()));
            await a.Cmd("quit");
            a.Proc.WaitForExit(10000);
            Assert.True(a.Proc.HasExited);
            Assert.Equal(0, a.Proc.ExitCode);
        }
        // Profil ve şifre kalıcı mı?
        var loaded = new ProfileStore(settings).Load();
        Assert.Equal(FakeIptvServer.Pass, loaded.Profiles.Single().Password);
        Assert.DoesNotContain(FakeIptvServer.Pass, File.ReadAllText(settings));
    }

    private async Task Shot(AppInstance app, string name)
    {
        var path = Path.Combine(ArtifactDir, name);
        var r = await app.Cmd("screenshot " + path);
        _out.WriteLine($"{name}: {r}");
    }
}
