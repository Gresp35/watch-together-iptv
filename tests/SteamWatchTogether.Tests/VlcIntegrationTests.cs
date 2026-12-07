using SteamWatchTogether.Iptv;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Tests.Infra;
using Xunit.Abstractions;

namespace SteamWatchTogether.Tests;

/// <summary>
/// Gerçek LibVLC oynatıcıları (görüntü/ses çıkışı kapalı) + gerçek TCP oturumu + sahte IPTV sunucusundan gerçek HTTP akışı.
/// </summary>
[Collection("vlc")]
public class VlcIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly FakeIptvServer _srv = new();
    public VlcIntegrationTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() => _srv.Dispose();

    private static async Task Until(Func<bool> cond, int timeoutMs, string what, Action? tick = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Zaman aşımı: " + what);
            tick?.Invoke();
            await Task.Delay(100);
        }
    }

    private string MovieUrl(string id = "201") => $"{_srv.BaseUrl}/movie/demo/p%40ss%20word/{id}.avi";
    private string EpUrl(string id) => $"{_srv.BaseUrl}/series/demo/p%40ss%20word/{id}.avi";

    [Fact]
    public async Task Single_player_plays_pauses_seeks_from_http()
    {
        using var p = new VlcPlayerController(headless: true);
        p.Load(new MediaRef { Url = MovieUrl(), Title = "Film", Kind = MediaKind.Movie }, 0, false);
        await Until(() => p.Status == PlayerStatus.Playing && p.PositionMs > 500, 15000, "oynatma başladı");
        Assert.InRange(p.LengthMs, 85_000, 95_000);
        p.Pause();
        await Until(() => p.Status == PlayerStatus.Paused, 5000, "duraklatıldı");
        var at = p.PositionMs;
        await Task.Delay(1000);
        Assert.InRange(p.PositionMs, at - 50, at + 50);
        p.Seek(45_000);
        await Until(() => Math.Abs(p.PositionMs - 45_000) < 1500, 8000, "sarma");
        p.Play();
        await Until(() => p.Status == PlayerStatus.Playing && p.PositionMs > 46_000, 8000, "devam");
        p.Stop();
        await Until(() => p.Status == PlayerStatus.Stopped, 5000, "durdu");
        Assert.Null(p.CurrentUrl);
    }

    [Fact]
    public async Task Load_with_start_offset_and_paused()
    {
        using var p = new VlcPlayerController(headless: true);
        p.Load(new MediaRef { Url = MovieUrl(), Title = "Film", Kind = MediaKind.Movie }, 30_000, paused: true);
        await Until(() => p.Status == PlayerStatus.Paused, 15000, "duraklatılmış açılış");
        await Until(() => p.PositionMs is >= 29_000 and <= 32_000, 5000, $"konum 30 sn (şu an {p.PositionMs})");
        await Task.Delay(1500);
        Assert.Equal(PlayerStatus.Paused, p.Status);
        Assert.InRange(p.PositionMs, 29_000, 32_000);
    }

    [Fact]
    public async Task Ended_event_fires_for_short_clip()
    {
        using var p = new VlcPlayerController(headless: true);
        var ended = new TaskCompletionSource();
        p.Ended += () => ended.TrySetResult();
        p.Load(new MediaRef { Url = EpUrl("301"), Title = "Kısa", Kind = MediaKind.Episode }, 0, false);
        var done = await Task.WhenAny(ended.Task, Task.Delay(20_000));
        Assert.Same(ended.Task, done);
        Assert.Equal(PlayerStatus.Ended, p.Status);
    }

    [Fact]
    public async Task Bad_url_reports_error()
    {
        using var p = new VlcPlayerController(headless: true);
        var err = new TaskCompletionSource<string>();
        p.Error += e => err.TrySetResult(e);
        p.Load(new MediaRef { Url = $"{_srv.BaseUrl}/movie/demo/yanlis/201.avi", Title = "x", Kind = MediaKind.Movie }, 0, false);
        var done = await Task.WhenAny(err.Task, Task.Delay(15_000));
        Assert.Same(err.Task, done);
        Assert.Equal(PlayerStatus.Error, p.Status);
    }

    [Fact]
    public async Task Three_real_players_stay_in_sync_over_tcp()
    {
        using var hostT = new TcpHostTransport("Host", 0, null, loopbackOnly: true);
        using var aT = await TcpClientTransport.ConnectAsync($"127.0.0.1:{hostT.Port}", "Ayşe");
        using var bT = await TcpClientTransport.ConnectAsync($"127.0.0.1:{hostT.Port}", "Burak");
        using var hp = new VlcPlayerController(true);
        using var ap = new VlcPlayerController(true);
        using var bp = new VlcPlayerController(true);
        using var hs = new SyncSession(hostT, hp);
        using var asn = new SyncSession(aT, ap);
        using var bs = new SyncSession(bT, bp);
        var players = new[] { hp, ap, bp };
        void Tick() { hs.Tick(); asn.Tick(); bs.Tick(); }

        await Until(() => aT.Members.Count == 3 && bT.Members.Count == 3, 5000, "üyeler");

        // İzleyici film açar
        asn.Load(new MediaRef { Url = MovieUrl(), Title = "Uzun Test Filmi", Kind = MediaKind.Movie });
        await Until(() => players.All(p => p.Status == PlayerStatus.Playing && p.PositionMs > 1000), 20_000, "herkes oynatıyor", Tick);
        for (int i = 0; i < 30; i++) { Tick(); await Task.Delay(100); }
        Log("oynatma", players);
        AssertClose(players, 1500);

        // Başka izleyici duraklatır
        bs.Pause();
        await Until(() => players.All(p => p.Status == PlayerStatus.Paused), 8000, "herkes duraklattı", Tick);
        for (int i = 0; i < 50; i++) { Tick(); await Task.Delay(100); } // duraklatılmışken hizalama
        Log("duraklatma", players);
        AssertClose(players, 900);

        // Sarma
        asn.Seek(60_000);
        await Until(() => players.All(p => Math.Abs(p.PositionMs - 60_000) < 1500), 10_000, "herkes 60. saniyede", Tick);

        // Devam
        hs.Play();
        await Until(() => players.All(p => p.Status == PlayerStatus.Playing), 8000, "herkes devam etti", Tick);
        for (int i = 0; i < 40; i++) { Tick(); await Task.Delay(100); }
        Log("devam", players);
        AssertClose(players, 1500);
        Assert.All(players, p => Assert.InRange(p.PositionMs, 61_000, 70_000));

        // Bir izleyiciyi kasten 10 sn geriye at: sapma düzeltmesi
        bp.Seek(bp.PositionMs - 10_000);
        await Task.Delay(1500);
        await Until(() => Math.Abs(bp.PositionMs - hp.PositionMs) < 2500, 15_000, "sapma düzeltildi", Tick);

        // Yeni bölüm kuyruğu + otomatik sonraki bölüm (kısa klipler)
        var eps = new[] { "301", "302", "303" }.Select((id, i) => new MediaRef { Url = EpUrl(id), Title = $"S01E0{i + 1}", Kind = MediaKind.Episode, Season = 1, Episode = i + 1 }).ToList();
        hs.Load(eps[0], eps, 0);
        await Until(() => players.All(p => p.CurrentUrl == eps[0].Url && p.Status == PlayerStatus.Playing), 15_000, "bölüm 1", Tick);
        await Until(() => players.All(p => p.CurrentUrl == eps[1].Url && p.Status == PlayerStatus.Playing), 25_000, "otomatik bölüm 2", Tick);
        bs.Next();
        await Until(() => players.All(p => p.CurrentUrl == eps[2].Url), 10_000, "elle bölüm 3", Tick);

        // Durdur
        asn.Stop();
        await Until(() => players.All(p => p.Status == PlayerStatus.Stopped), 8000, "herkes durdu", Tick);
    }

    private void Log(string tag, VlcPlayerController[] ps) => _out.WriteLine($"{tag}: " + string.Join(" | ", ps.Select(p => $"{p.Status} {p.PositionMs}ms")));

    private static void AssertClose(VlcPlayerController[] ps, long tol)
    {
        var positions = ps.Select(p => p.PositionMs).ToArray();
        Assert.True(positions.Max() - positions.Min() <= tol, $"Konumlar arası fark çok büyük: {string.Join(", ", positions)}");
    }
}

[Collection("vlc")]
public class TrackSelectionTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly FakeIptvServer _srv = new();
    public TrackSelectionTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() => _srv.Dispose();

    private static async Task Until(Func<bool> cond, int timeoutMs, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Zaman aşımı: " + what);
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Audio_track_and_subtitle_switch_over_http()
    {
        var mkv = TestVideo.GetMultiTrackMkv();
        using var p = new VlcPlayerController(headless: true);
        p.Load(new MediaRef { Url = $"{_srv.BaseUrl}/movie/demo/p%40ss%20word/205.mkv", Title = "Çok dilli", Kind = MediaKind.Movie }, 0, false);
        await Until(() => p.Status == PlayerStatus.Playing && p.PositionMs > 1000, 15000, "oynuyor");
        foreach (var t in p.Player.AudioTrackDescription) _out.WriteLine($"audio {t.Id} {t.Name}");
        foreach (var t in p.Player.SpuDescription) _out.WriteLine($"spu {t.Id} {t.Name}");
        Assert.Equal(3, p.Player.AudioTrackDescription.Length); // Kapalı + 2 parça
        Assert.Equal(0, p.Player.AudioTrack);
        Assert.True(p.Player.SetAudioTrack(1));
        await Until(() => p.Player.AudioTrack == 1, 3000, "2. ses parçası");
        var srt = Path.Combine(Path.GetDirectoryName(mkv)!, "multi_en.srt");
        Assert.True(p.Player.AddSlave(LibVLCSharp.Shared.MediaSlaveType.Subtitle, new Uri(srt).AbsoluteUri, true));
        await Until(() => p.Player.SpuDescription.Length == 2 && p.Player.Spu >= 0, 5000, "altyazı eklendi");
        Assert.True(p.Player.SetSpu(-1));
        await Until(() => p.Player.Spu == -1, 3000, "altyazı kapandı");
        Assert.Equal(1, p.Player.AudioTrack);
    }
}

[Collection("vlc")]
public class SubtitleOnHardwareCodecTests
{
    private readonly ITestOutputHelper _out;
    public SubtitleOnHardwareCodecTests(ITestOutputHelper o) { _out = o; }

    /// <summary>
    /// H.264 gibi donanımla çözülebilen bir videoda seçilen altyazı karelere çizilmeli (donanım çözmede VLC çizmiyordu).
    /// SWT_H264 ortam değişkeni yerel bir H.264 MP4 dosyasını gösterir; yoksa test atlanır.
    /// </summary>
    [Fact]
    public async Task Subtitle_is_burned_into_frames_for_h264()
    {
        var src = Environment.GetEnvironmentVariable("SWT_H264");
        if (string.IsNullOrEmpty(src) || !File.Exists(src)) return;
        TestVideo.GetMultiTrackMkv();
        var srt = Path.Combine(Path.GetTempPath(), "swt-tests", "multi_en.srt");
        using var sink = new VideoFrameSink();
        using var p = new VlcPlayerController(headless: false, sink: sink);
        p.Mute = true;
        p.Load(new MediaRef { Url = new Uri(src).AbsoluteUri, Title = "h264", Kind = MediaKind.Movie }, 0, false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!(p.Status == PlayerStatus.Playing && p.PositionMs > 500) && sw.ElapsedMilliseconds < 15000) await Task.Delay(100);
        Assert.True(p.Player.AddSlave(LibVLCSharp.Shared.MediaSlaveType.Subtitle, new Uri(srt).AbsoluteUri, true));
        // 2 sn'lik altyazıların ortasına denk gelen bir an bekle
        sw.Restart();
        while (!(p.Player.Spu >= 0 && p.PositionMs % 2000 is > 600 and < 1200 && p.PositionMs > 3000) && sw.ElapsedMilliseconds < 15000) await Task.Delay(20);
        await Task.Delay(150);
        int w = sink.Width, h = sink.Height;
        using var bmp = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque));
        Assert.True(sink.CopyTo(bmp.GetPixels(), bmp.RowBytes, w, h));
        using (var f = File.Create(Path.Combine(Path.GetTempPath(), "swt-e2e", "h264_altyazi.png"))) bmp.Encode(f, SkiaSharp.SKEncodedImageFormat.Png, 90);
        // Altyazı alt ortada beyaz yazı: alt %20'lik orta bölgede neredeyse beyaz piksel say
        int white = 0;
        for (int y = (int)(h * 0.8); y < h; y++)
            for (int x = w / 4; x < w * 3 / 4; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red > 235 && c.Green > 235 && c.Blue > 235) white++;
            }
        _out.WriteLine($"{w}x{h} t={p.PositionMs} spu={p.Player.Spu} white={white}");
        Assert.True(white > 200, $"altyazı görünmüyor (beyaz piksel {white})");
    }
}
