using System.Diagnostics;
using System.Text.Json;
using SteamWatchTogether.Iptv;

namespace SteamWatchTogether.Tests;

public partial class AppE2ETests
{
    private static async Task<JsonElement> WaitMedia(AppInstance app, Func<JsonElement, bool> cond, string what, int timeoutMs = 20000)
    {
        var sw = Stopwatch.StartNew();
        JsonElement st = default;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            st = JsonDocument.Parse(await app.Cmd("media")).RootElement.Clone();
            if (cond(st)) return st;
            await Task.Delay(200);
        }
        throw new TimeoutException($"Zaman aşımı: {what}\nSon durum: {st}");
    }

    [Fact]
    public async Task Two_windows_youtube_voice_and_camera_over_lan()
    {
        int lanPort = AppInstance.FreePort();
        using var a = new AppInstance($"--no-steam --name Ali --settings \"{MakeSettings(ProfileType.Xtream)}\"");
        using var b = new AppInstance($"--no-steam --name Ayse --settings \"{MakeSettings(ProfileType.M3u)}\"");
        await a.ConnectAsync(); await b.ConnectAsync();
        Assert.Equal("OK", await a.Cmd($"lanhost {lanPort}"));
        Assert.Equal("OK", await b.Cmd($"lanjoin 127.0.0.1:{lanPort}"));
        await WaitState(a, s => s.GetProperty("members").GetArrayLength() == 2, "A 2 üye");
        await WaitState(b, s => s.GetProperty("members").GetArrayLength() == 2, "B 2 üye");
        await WaitMedia(a, m => m.GetProperty("active").GetBoolean(), "A medya hazır");
        await WaitMedia(b, m => m.GetProperty("active").GetBoolean(), "B medya hazır");
        await a.Cmd("party 1"); await b.Cmd("party 1");

        // 1) Sesli sohbet: A konuşur (sentetik ton), B duyar ve A'yı "konuşuyor" görür
        await a.Cmd("voicetest 1");
        var mb = await WaitMedia(b, m => m.GetProperty("audioRecv").GetInt64() > 20 && m.GetProperty("speaking").EnumerateArray().Any(x => x.GetString() == "Ali"), "B A'yı duyuyor");
        _out.WriteLine("B medya: " + mb);
        await a.Cmd("voicetest 0");
        await WaitMedia(b, m => !m.GetProperty("speaking").EnumerateArray().Any(), "B sessizlik");

        // 2) Kamera: A kamerayı açar (sentetik görüntü), B'nin sohbet panelinde A'nın karosu belirir
        await a.Cmd("camtest");
        mb = await WaitMedia(b, m => m.GetProperty("tiles").EnumerateObject().Any(t => t.Value.GetInt64() > 10), "B A'nın kamerasını görüyor");
        var ma = await WaitMedia(a, m => m.GetProperty("tiles").TryGetProperty("__me", out var me) && me.GetInt64() > 5, "A kendi önizlemesi");
        _out.WriteLine("A: " + ma + "\nB: " + mb);
        await Task.Delay(800);
        await Shot(a, "20_A_kamera_sohbet.png"); await Shot(b, "20_B_kamera_sohbet.png");
        await a.Cmd("camoff");
        await WaitMedia(b, m => !m.GetProperty("tiles").EnumerateObject().Any(), "B karo kalktı", 8000);

        // 3) YouTube: B (misafir) bağlantı açar -> ikisinde de aynı video aynı yerde oynar
        Assert.Equal("OK", await b.Cmd("youtube https://youtu.be/aqz-KE-bpKQ?t=30"));
        var sa = await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 31_000, "A YouTube oynatıyor", 45000);
        var sb = await WaitState(b, s => PStatus(s) == "Playing" && PPos(s) > 31_000, "B YouTube oynatıyor", 45000);
        Assert.Equal("https://www.youtube.com/watch?v=aqz-KE-bpKQ", PUrl(sa));
        Assert.Equal(PUrl(sa), PUrl(sb));
        Assert.Contains("Big Buck Bunny", sa.GetProperty("session").GetProperty("title").GetString());
        // Açılış süreleri farklı olabilir (her taraf akışı kendisi çözer); sapma düzeltmesi birkaç saniyede hizalamalı
        long gap = long.MaxValue;
        for (int i = 0; i < 20 && gap > 1500; i++)
        {
            await Task.Delay(1000);
            sa = await a.State(); sb = await b.State();
            gap = Math.Abs(PPos(sa) - PPos(sb));
            _out.WriteLine($"YouTube t+{i + 1}s A={PPos(sa)} ({PStatus(sa)}) B={PPos(sb)} ({PStatus(sb)})");
        }
        Assert.InRange(gap, 0, 1500);
        await Shot(a, "21_A_youtube.png");

        // Senkron duraklat / sar / devam
        async Task Dump(string tag)
        {
            var x = await a.State(); var y = await b.State();
            string F(JsonElement e) { var se = e.GetProperty("session"); return $"seq={se.GetProperty("seq")} playing={se.GetProperty("playing")} pos={se.GetProperty("pos")} last={se.GetProperty("LastAction")}/{se.GetProperty("LastActionBy")} player={PStatus(e)}@{PPos(e)}"; }
            _out.WriteLine($"[{tag}] A: {F(x)} | B: {F(y)}");
        }
        await a.Cmd("pause");
        await WaitState(b, s => PStatus(s) == "Paused", "B YouTube duraklatıldı");
        await Dump("pause sonrası");
        await b.Cmd("seek 200000");
        for (int i = 0; i < 6; i++) { await Task.Delay(500); await Dump("seek+" + i); }
        await WaitState(a, s => Math.Abs(PPos(s) - 200_000) < 3000, "A YouTube 200s", 30000);
        await b.Cmd("toggle");
        for (int i = 0; i < 6; i++) { await Task.Delay(500); await Dump("toggle+" + i); }
        await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 200_500, "A YouTube devam", 30000);
        await WaitState(b, s => PStatus(s) == "Playing" && PPos(s) > 200_500, "B YouTube devam", 30000);

        // Duraklatıp IPTV'ye geçiş (çökme regresyonu)
        await a.Cmd("pause");
        await WaitState(b, s => PStatus(s) == "Paused", "B duraklatıldı (geçiş öncesi)");
        await a.Cmd("playlib movie 0");
        await WaitState(b, s => (PUrl(s) ?? "").Contains("/movie/") && PStatus(s) == "Playing", "B IPTV filmine geçti", 30000);
        Assert.False(a.Proc.HasExited); Assert.False(b.Proc.HasExited);
    }

    [Fact]
    public async Task Real_webcam_opens_if_present()
    {
        using var a = new AppInstance($"--no-steam --name Ali --settings \"{MakeSettings(ProfileType.Xtream)}\"");
        await a.ConnectAsync();
        var dev = JsonDocument.Parse(await a.Cmd("devices")).RootElement;
        _out.WriteLine(dev.ToString());
        if (dev.GetProperty("cameras").GetArrayLength() == 0) { _out.WriteLine("kamera yok: atlandı"); return; }
        Assert.Equal("OK", await a.Cmd($"lanhost {AppInstance.FreePort()}"));
        await WaitMedia(a, m => m.GetProperty("active").GetBoolean(), "medya hazır");
        var r = await a.Cmd("camon");
        if (r != "OK") { _out.WriteLine("kamera açılamadı (başka uygulama kullanıyor olabilir): " + r); return; }
        var m = await WaitMedia(a, m => m.GetProperty("tiles").TryGetProperty("__me", out var me) && me.GetInt64() > 10, "gerçek kamera kareleri", 15000);
        _out.WriteLine(m.ToString());
        await a.Cmd("party 1");
        await Shot(a, "22_gercek_kamera.png");
        // Cihaz ayarları penceresi: açık kamerayla önizleme aynı görüntüyü kullanır
        await a.Cmd("devsettings");
        await Task.Delay(2500);
        await Shot(a, "23_cihaz_ayarlari.png");
        await a.Cmd("closedialogs");
        await a.Cmd("camoff");
    }
}
