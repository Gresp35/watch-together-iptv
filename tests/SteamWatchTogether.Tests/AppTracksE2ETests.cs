using System.Text.Json;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Tests.Infra;

namespace SteamWatchTogether.Tests;

public partial class AppE2ETests
{
    private static async Task<JsonElement> Tracks(AppInstance app) => JsonDocument.Parse(await app.Cmd("tracks")).RootElement.Clone();

    [Fact]
    public async Task Audio_and_subtitle_tracks_can_be_selected_in_room()
    {
        int lanPort = AppInstance.FreePort();
        using var a = new AppInstance($"--no-steam --name Ali --settings \"{MakeSettings(ProfileType.Xtream)}\"");
        using var b = new AppInstance($"--no-steam --name Veli --settings \"{MakeSettings(ProfileType.Xtream)}\"");
        await a.ConnectAsync(); await b.ConnectAsync();
        Assert.Equal("OK", await a.Cmd($"lanhost {lanPort}"));
        Assert.Equal("OK", await b.Cmd($"lanjoin 127.0.0.1:{lanPort}"));
        await WaitState(a, s => s.GetProperty("members").GetArrayLength() == 2, "A 2 üye");

        var mkv = TestVideo.GetMultiTrackMkv();
        await a.Cmd($"load {_srv.BaseUrl}/movie/demo/p%40ss%20word/205.mkv|Çok Dilli Film|Movie");
        await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 1500, "A oynatıyor");
        await WaitState(b, s => PStatus(s) == "Playing" && PPos(s) > 1500, "B oynatıyor");
        var srt = Path.Combine(Path.GetDirectoryName(mkv)!, "multi_en.srt");
        await b.Cmd("subfile " + srt);
        await Task.Delay(1500);

        _out.WriteLine("B tracks: " + await b.Cmd("tracks"));

        // Ses dili: 2. parça ("Track 2", menüde 3. öğe: Disable, Track 1, Track 2)
        _out.WriteLine("RAW audio: " + await b.Cmd("tracksraw 0 2"));
        await Task.Delay(1000);
        var t = await Tracks(b);
        _out.WriteLine("after audio: " + t);
        Assert.Equal(1, t.GetProperty("audio").GetInt32());

        // Altyazı: harici English
        Assert.False(t.GetProperty("menuOpen").GetBoolean()); // seçimden sonra menü kapanır

        // Altyazı: önce "Kapalı", sonra harici English
        _out.WriteLine("RAW spu off: " + await b.Cmd("tracksraw 1 0"));
        await Task.Delay(800);
        t = await Tracks(b);
        Assert.Equal(-1, t.GetProperty("spu").GetInt32());
        _out.WriteLine("RAW spu on: " + await b.Cmd("tracksraw 1 1"));
        await Task.Delay(1000);
        t = await Tracks(b);
        _out.WriteLine("after spu: " + t);
        Assert.NotEqual(-1, t.GetProperty("spu").GetInt32());

        // Odadaki eşitleme (sarma/duraklatma) seçimleri sıfırlamamalı
        await a.Cmd("seek 20000");
        await Task.Delay(2500);
        await a.Cmd("pause");
        await Task.Delay(1500);
        await a.Cmd("play");
        await Task.Delay(6000);
        t = await Tracks(b);
        _out.WriteLine("after sync: " + t);
        await Shot(b, "31_B_altyazi.png");
        Assert.Equal(1, t.GetProperty("audio").GetInt32());
        Assert.NotEqual(-1, t.GetProperty("spu").GetInt32());
    }
}
