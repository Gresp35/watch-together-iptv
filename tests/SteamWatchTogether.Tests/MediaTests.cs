using System.Collections.Concurrent;
using SkiaSharp;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Video;
using SteamWatchTogether.Voice;
using Xunit.Abstractions;

namespace SteamWatchTogether.Tests;

/// <summary>Bellek içi medya kanalı çifti (Steam P2P / LAN yerine).</summary>
internal sealed class LoopChannel : IMediaChannel
{
    public readonly ConcurrentQueue<(string, byte[])> Inbox = new();
    public LoopChannel? Peer;
    public string Id = "";
    public int DropEvery; // >0: her N. güvenilmez paketi düşür (kayıp benzetimi)
    private int _n;
    public int MaxUnreliablePacket => 1200;
    public void SendMedia(byte[] data, int length, bool reliable)
    {
        Assert.True(reliable || length <= MaxUnreliablePacket, $"paket çok büyük: {length}");
        if (!reliable && DropEvery > 0 && ++_n % DropEvery == 0) return;
        Peer!.Inbox.Enqueue((Id, data.AsSpan(0, length).ToArray()));
    }
    public bool TryReceiveMedia(out string senderId, out byte[] data)
    {
        if (Inbox.TryDequeue(out var x)) { (senderId, data) = x; return true; }
        senderId = ""; data = Array.Empty<byte>(); return false;
    }
    public static (LoopChannel a, LoopChannel b) Pair()
    {
        var a = new LoopChannel { Id = "A" }; var b = new LoopChannel { Id = "B" };
        a.Peer = b; b.Peer = a; return (a, b);
    }
}

public class YouTubeLinkTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=aqz-KE-bpKQ", "aqz-KE-bpKQ")]
    [InlineData("https://youtu.be/aqz-KE-bpKQ?t=42", "aqz-KE-bpKQ")]
    [InlineData("youtube.com/shorts/aqz-KE-bpKQ", "aqz-KE-bpKQ")]
    [InlineData("https://m.youtube.com/watch?v=aqz-KE-bpKQ&list=PL123", "aqz-KE-bpKQ")]
    [InlineData("https://www.youtube.com/embed/aqz-KE-bpKQ", "aqz-KE-bpKQ")]
    [InlineData("şuna bak https://www.youtube.com/watch?v=aqz-KE-bpKQ çok iyi", "aqz-KE-bpKQ")]
    public void Recognises_youtube_links(string text, string id)
    {
        Assert.True(YouTube.TryGetVideoId(text, out var got));
        Assert.Equal(id, got);
    }

    [Theory]
    [InlineData("merhaba")]
    [InlineData("http://example.com/watch?v=aqz-KE-bpKQ")]
    [InlineData("http://192.168.1.5/live/1.ts")]
    public void Ignores_non_youtube(string text) => Assert.False(YouTube.TryGetVideoId(text, out _));

    [Theory]
    [InlineData("https://youtu.be/x?t=90", 90_000)]
    [InlineData("https://www.youtube.com/watch?v=x&t=1m30s", 90_000)]
    [InlineData("https://www.youtube.com/watch?v=x&t=1h2m3s", 3_723_000)]
    [InlineData("https://www.youtube.com/watch?v=x", 0)]
    public void Parses_start_time(string url, long ms) => Assert.Equal(ms, YouTube.StartMsFromUrl(url));
}

public class MediaChatTests
{
    private static void PumpBoth(MediaChat a, MediaChat b, int ms)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end) { a.Pump(); b.Pump(); Thread.Sleep(20); }
    }

    [Fact]
    public void Video_frames_are_chunked_and_reassembled()
    {
        var (ca, cb) = LoopChannel.Pair();
        using var a = new MediaChat(ca); using var b = new MediaChat(cb);
        var got = new List<(string, byte[])>();
        b.VideoFrame += (id, j) => got.Add((id, j));
        var rnd = new Random(1);
        var frame1 = new byte[17_345]; rnd.NextBytes(frame1);
        var frame2 = new byte[900]; rnd.NextBytes(frame2);
        a.SendVideoFrame(frame1); a.Pump(); b.Pump();
        a.SendVideoFrame(frame2); a.Pump(); b.Pump();
        Assert.Equal(2, got.Count);
        Assert.Equal("A", got[0].Item1);
        Assert.Equal(frame1, got[0].Item2);
        Assert.Equal(frame2, got[1].Item2);

        // Kamera kapatma: alıcıda karo kalkmalı
        string? stopped = null;
        b.VideoStopped += id => stopped = id;
        a.SendVideoOff(); a.Pump(); b.Pump();
        Assert.Equal("A", stopped);
    }

    [Fact]
    public void Lost_chunk_drops_only_that_frame()
    {
        var state = new Dictionary<string, object>();
        var (ca, cb) = LoopChannel.Pair();
        using var a = new MediaChat(ca);
        var frame = new byte[5000]; new Random(2).NextBytes(frame);
        a.SendVideoFrame(frame); a.Pump();
        var pkts = new List<byte[]>();
        while (cb.TryReceiveMedia(out _, out var d)) pkts.Add(d);
        Assert.Equal(5, pkts.Count);
        // 3. parça kayıp
        byte[]? done = null;
        for (int i = 0; i < pkts.Count; i++) if (i != 2) done ??= MediaChat.Reassemble(state, "A", pkts[i]);
        Assert.Null(done);
        // Sonraki kare tam gelirse çıkar
        a.SendVideoFrame(frame); a.Pump();
        while (cb.TryReceiveMedia(out _, out var d)) done ??= MediaChat.Reassemble(state, "A", d);
        Assert.Equal(frame, done);
    }

    [Fact]
    public void Voice_is_opus_encoded_sent_and_detected_as_speaking()
    {
        var (ca, cb) = LoopChannel.Pair();
        using var a = new MediaChat(ca); using var b = new MediaChat(cb);
        a.TestTone = true;
        a.SetTransmit(true, voiceActivated: false);
        PumpBoth(a, b, 600);
        Assert.True(a.AudioPacketsSent >= 15, $"gönderilen {a.AudioPacketsSent}");
        Assert.Equal(a.AudioPacketsSent, b.AudioPacketsReceived);
        Assert.True(b.IsSpeaking("A"));
        Assert.True(a.LocalSpeaking);
        a.SetTransmit(false);
        PumpBoth(a, b, 600);
        Assert.False(b.IsSpeaking("A"));
    }

    [Fact]
    public void Voice_survives_packet_loss()
    {
        var (ca, cb) = LoopChannel.Pair();
        ca.DropEvery = 4;
        using var a = new MediaChat(ca); using var b = new MediaChat(cb);
        a.TestTone = true; a.SetTransmit(true, voiceActivated: false);
        PumpBoth(a, b, 500);
        Assert.True(b.AudioPacketsReceived > 0 && b.AudioPacketsReceived < a.AudioPacketsSent);
        Assert.True(b.IsSpeaking("A"));
    }

    [Fact]
    public void Opus_roundtrip_preserves_signal()
    {
        Concentus.OpusCodecFactory.AttemptToUseNativeLibrary = false;
        var enc = Concentus.OpusCodecFactory.CreateEncoder(48000, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP, null);
        var dec = Concentus.OpusCodecFactory.CreateDecoder(48000, 1, null);
        var pcm = new short[960]; var outPcm = new short[5760]; var pkt = new byte[1275];
        double energyIn = 0, energyOut = 0;
        for (int f = 0; f < 20; f++)
        {
            for (int i = 0; i < 960; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * (f * 960 + i) / 48000.0) * 10000);
            int n = enc.Encode(pcm, 960, pkt, pkt.Length);
            Assert.InRange(n, 1, 200); // ~32 kbit/sn
            int m = dec.Decode(pkt.AsSpan(0, n), outPcm, 5760, false);
            Assert.Equal(960, m);
            if (f > 3) { energyIn += MicCapture.Rms(pcm); energyOut += MicCapture.Rms(outPcm.AsSpan(0, m)); }
        }
        Assert.InRange(energyOut / energyIn, 0.6, 1.4);
    }

    [Fact]
    public void Audio_and_camera_devices_can_be_listed()
    {
        var mics = AudioDevices.Microphones();
        var spk = AudioDevices.Speakers();
        var cams = Cameras.List();
        // Liste boş olabilir (CI); ama hata fırlatmamalı ve adlar düzgün olmalı
        Assert.All(mics, m => Assert.False(string.IsNullOrWhiteSpace(m)));
        Assert.All(cams, c => Assert.False(string.IsNullOrWhiteSpace(c.Name)));
        Assert.Equal("Mikrofon (X)", AudioDevices.Pretty("OpenAL Soft on Mikrofon (X)"));
        Assert.Equal("Sistem varsayılanı", AudioDevices.Pretty(null));
        Assert.NotNull(spk);
    }

    [Fact]
    public void Camera_frames_are_downscaled_to_small_jpeg()
    {
        using var bmp = new SKBitmap(1280, 720);
        using (var c = new SKCanvas(bmp)) { c.Clear(SKColors.DarkRed); c.DrawCircle(640, 360, 200, new SKPaint { Color = SKColors.White }); }
        var jpeg = CameraCapture.Encode(bmp, 384, 288, 62)!;
        Assert.True(jpeg.Length < 25_000, $"{jpeg.Length} bayt");
        using var back = SKBitmap.Decode(jpeg);
        Assert.Equal(384, back.Width);
        Assert.Equal(216, back.Height);
        Assert.True(jpeg.Length / MediaChat.VideoChunk < 255);
    }

    [Fact]
    public void Mac_raw_bgra_frame_with_row_padding_decodes_correctly()
    {
        // FlashCap macOS: 54 bayt BMP başlığı + yukarıdan aşağı 32BGRA, satır sonunda dolgu (bytesPerRow > w*4)
        const int w = 100, h = 60, stride = 448; // 400 + 48 bayt dolgu
        var buf = new byte[54 + stride * h];
        buf[0] = 0x42; buf[1] = 0x4d;
        BitConverter.GetBytes(54).CopyTo(buf, 10);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = 54 + y * stride + x * 4;
                bool top = y < h / 2;                 // üst yarı kırmızı, alt yarı yeşil
                buf[i] = 0; buf[i + 1] = top ? (byte)0 : (byte)200; buf[i + 2] = top ? (byte)220 : (byte)0; buf[i + 3] = 0;
            }
            for (int p = w * 4; p < stride; p++) buf[54 + y * stride + p] = 0xFF; // çöp dolgu (beyaz)
        }
        using var bmp = CameraCapture.DecodeRawBgra(buf, w, h)!;
        Assert.NotNull(bmp);
        var tl = bmp.GetPixel(0, 0); var tr = bmp.GetPixel(w - 1, 0); var bl = bmp.GetPixel(0, h - 1); var br = bmp.GetPixel(w - 1, h - 1);
        Assert.Equal(new SKColor(220, 0, 0, 255), tl);
        Assert.Equal(new SKColor(220, 0, 0, 255), tr);   // dolgu kaymaya yol açmıyor
        Assert.Equal(new SKColor(0, 200, 0, 255), bl);   // ters çevrilmiyor
        Assert.Equal(new SKColor(0, 200, 0, 255), br);
        Assert.NotNull(CameraCapture.Encode(bmp, 384, 288, 62));
    }

    [Fact]
    public void Mac_camera_uses_only_bgra_format()
    {
        var fps = new FlashCap.Utilities.Fraction(30, 1);
        var chars = new[]
        {
            new FlashCap.VideoCharacteristics(FlashCap.PixelFormats.UYVY, 640, 480, fps),
            new FlashCap.VideoCharacteristics(FlashCap.PixelFormats.YUYV, 640, 480, fps),
            new FlashCap.VideoCharacteristics(FlashCap.PixelFormats.ARGB32, 1280, 720, fps),
            new FlashCap.VideoCharacteristics(FlashCap.PixelFormats.ARGB32, 640, 480, fps),
        };
        var mac = Cameras.Choose(chars, mac: true)!;
        Assert.Equal(FlashCap.PixelFormats.ARGB32, mac.PixelFormat);
        Assert.Equal(640, mac.Width);
        Assert.Null(Cameras.Choose(chars[..2], mac: true)); // BGRA yoksa VLC yedeğine düşülür
        Assert.NotNull(Cameras.Choose(chars[..2], mac: false));
    }
}

public class LanMediaTests
{
    [Fact]
    public async Task Lan_relays_media_to_others_but_not_back_to_sender()
    {
        using var host = new TcpHostTransport("Host", 0, null, loopbackOnly: true);
        using var c1 = await TcpClientTransport.ConnectAsync($"127.0.0.1:{host.Port}", "C1");
        using var c2 = await TcpClientTransport.ConnectAsync($"127.0.0.1:{host.Port}", "C2");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (host.Members.Count < 3 && sw.ElapsedMilliseconds < 5000) await Task.Delay(50);

        c1.SendMedia(new byte[] { 1, 2, 3, 9 }, 3, reliable: false);
        host.SendMedia(new byte[] { 7, 7 }, 2, reliable: true);

        async Task<List<(string id, byte[] d)>> Drain(IMediaChannel ch, int expect)
        {
            var list = new List<(string, byte[])>();
            var t = System.Diagnostics.Stopwatch.StartNew();
            while (list.Count < expect && t.ElapsedMilliseconds < 5000)
            {
                while (ch.TryReceiveMedia(out var id, out var d)) list.Add((id, d));
                await Task.Delay(20);
            }
            await Task.Delay(300);
            while (ch.TryReceiveMedia(out var id, out var d)) list.Add((id, d));
            return list;
        }
        var atHost = await Drain(host, 1);
        var atC2 = await Drain(c2, 2);
        var atC1 = await Drain(c1, 1);
        Assert.Single(atHost);
        Assert.Equal(c1.LocalId, atHost[0].id);
        Assert.Equal(new byte[] { 1, 2, 3 }, atHost[0].d);
        Assert.Equal(2, atC2.Count);
        Assert.Contains(atC2, x => x.id == c1.LocalId && x.d.SequenceEqual(new byte[] { 1, 2, 3 }));
        Assert.Contains(atC2, x => x.id == host.LocalId && x.d.SequenceEqual(new byte[] { 7, 7 }));
        Assert.Single(atC1); // yalnızca host'unki; kendi paketi geri gelmez
        Assert.Equal(host.LocalId, atC1[0].id);
    }
}

[Collection("vlc")]
public class YouTubePlaybackTests
{
    private readonly ITestOutputHelper _out;
    public YouTubePlaybackTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public async Task Youtube_link_resolves_and_plays_with_audio_and_seeks()
    {
        const string url = "https://www.youtube.com/watch?v=aqz-KE-bpKQ"; // Big Buck Bunny (Blender, CC-BY)
        var info = await YouTube.GetInfoAsync("https://youtu.be/aqz-KE-bpKQ");
        _out.WriteLine($"{info.Title} · {info.Author} · {info.Duration}");
        Assert.Contains("Big Buck Bunny", info.Title);
        Assert.False(info.IsLive);
        var s = await YouTube.ResolveAsync(url);
        _out.WriteLine($"kalite {s.Quality}, ayrı ses: {s.AudioUrl != null}");
        Assert.NotNull(s.AudioUrl);

        using var p = new VlcPlayerController(headless: true);
        p.Load(new MediaRef { Url = url, Title = info.Title, Kind = MediaKind.Movie }, 60_000, paused: false);
        Assert.Equal(PlayerStatus.Opening, p.Status);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!(p.Status == PlayerStatus.Playing && p.PositionMs > 61_000) && sw.ElapsedMilliseconds < 30000) await Task.Delay(200);
        _out.WriteLine($"açılış {sw.ElapsedMilliseconds} ms, konum {p.PositionMs}, süre {p.LengthMs}, hata {p.LastError}");
        Assert.Equal(PlayerStatus.Playing, p.Status);
        Assert.InRange(p.PositionMs, 60_000, 75_000);
        Assert.InRange(p.LengthMs, 600_000, 700_000);
        Assert.True(p.Player.AudioTrackCount >= 2, "ses izi (input-slave) yok"); // devre dışı + 1 gerçek iz

        p.Seek(300_000);
        sw.Restart();
        while (Math.Abs(p.PositionMs - 300_000) > 3000 && sw.ElapsedMilliseconds < 15000) await Task.Delay(200);
        Assert.InRange(p.PositionMs, 297_000, 310_000);
        p.Pause();
        sw.Restart();
        while (p.Status != PlayerStatus.Paused && sw.ElapsedMilliseconds < 5000) await Task.Delay(100);
        Assert.Equal(PlayerStatus.Paused, p.Status);

        // Duraklatılmışken başka videoya geçmek / durdurmak çökertmemeli (libVLC prefetch hatası)
        p.Load(new MediaRef { Url = url, Title = info.Title, Kind = MediaKind.Movie }, 10_000, paused: false);
        sw.Restart();
        while (!(p.Status == PlayerStatus.Playing && p.PositionMs > 10_500) && sw.ElapsedMilliseconds < 30000) await Task.Delay(200);
        Assert.Equal(PlayerStatus.Playing, p.Status);
        p.Pause();
        await Task.Delay(1500);
        p.Stop();
        Assert.True(p.Flush(10000));
    }

    [Fact]
    public async Task Bad_youtube_link_reports_error()
    {
        using var p = new VlcPlayerController(headless: true);
        string? err = null;
        p.Error += e => err = e;
        p.Load(new MediaRef { Url = "https://www.youtube.com/watch?v=AAAAAAAAAAA", Title = "yok" }, 0, false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (err == null && sw.ElapsedMilliseconds < 30000) await Task.Delay(200);
        _out.WriteLine("hata: " + err);
        Assert.NotNull(err);
        Assert.Equal(PlayerStatus.Error, p.Status);
    }
}

[Collection("vlc")]
public class YouTubeLanguageTests
{
    private readonly ITestOutputHelper _out;
    public YouTubeLanguageTests(ITestOutputHelper o) { _out = o; }

    private static async Task Until(Func<bool> c, int ms, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!c()) { if (sw.ElapsedMilliseconds > ms) throw new TimeoutException(what); await Task.Delay(100); }
    }

    /// <summary>
    /// Çok dilli (dublajlı) video: orijinal dil (İngilizce) açılır, Türkçe dublaj seçilebilir, YouTube altyazıları eklenir
    /// ve seçilince ekrana çizilir.
    /// </summary>
    [Fact]
    public async Task Dubbed_video_opens_original_audio_and_offers_turkish_and_captions()
    {
        const string url = "https://www.youtube.com/watch?v=0e3GPea1Tyg";
        var s = await YouTube.ResolveAsync(url);
        _out.WriteLine(string.Join(", ", s.Audios.Select(a => $"{a.Language}:{a.Label}")));
        Assert.StartsWith("en", s.Audios[0].Language);
        Assert.Contains("orijinal", s.Audios[0].Label);
        Assert.Contains(s.Audios, a => a.Language == "tr" && a.Label == "Türkçe");

        using var sink = new VideoFrameSink();
        using var p = new VlcPlayerController(headless: false, sink: sink);
        p.Mute = true;
        p.Load(new MediaRef { Url = url, Title = "dub", Kind = MediaKind.Movie }, 30_000, false);
        await Until(() => p.Status == PlayerStatus.Playing && p.PositionMs > 31_000, 30000, "oynuyor");
        await Until(() => p.Player.AudioTrackDescription.Count(t => t.Id >= 0) == s.Audios.Count, 10000, "ses parçaları");
        var aIds = p.Player.AudioTrackDescription.Where(t => t.Id >= 0).Select(t => t.Id).ToList();
        _out.WriteLine($"audio ids {string.Join(",", aIds)} cur={p.Player.AudioTrack} labels={string.Join("|", p.AudioLabels)}");
        Assert.Equal(aIds[0], p.Player.AudioTrack); // orijinal dil seçili
        Assert.Equal(s.Audios.Count, p.AudioLabels.Count);

        await Until(() => p.SubtitleLabels.Count > 0 && p.Player.SpuDescription.Count(t => t.Id >= 0) == p.SubtitleLabels.Count, 30000, "altyazılar");
        _out.WriteLine("subs: " + string.Join("|", p.SubtitleLabels));
        await Task.Delay(1500);
        Assert.Equal(-1, p.Player.Spu); // altyazı kapalı başlar

        // Türkçe dublaja geç
        int trIdx = s.Audios.ToList().FindIndex(a => a.Language == "tr");
        Assert.True(p.Player.SetAudioTrack(aIds[trIdx]));
        await Until(() => p.Player.AudioTrack == aIds[trIdx], 5000, "Türkçe ses");

        // İlk altyazıyı aç ve ekranda çizildiğini doğrula
        p.MarkSubtitlePicked();
        var sId = p.Player.SpuDescription.First(t => t.Id >= 0).Id;
        Assert.True(p.Player.SetSpu(sId));
        int best = 0;
        for (int i = 0; i < 40 && best < 300; i++)
        {
            await Task.Delay(250);
            int w = sink.Width, h = sink.Height;
            using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            if (!sink.CopyTo(bmp.GetPixels(), bmp.RowBytes, w, h)) continue;
            int white = 0;
            for (int y = (int)(h * 0.75); y < h; y += 2)
                for (int x = w / 5; x < w * 4 / 5; x += 2)
                { var c = bmp.GetPixel(x, y); if (c.Red > 240 && c.Green > 240 && c.Blue > 240) white++; }
            if (white > best)
            {
                best = white;
                using var f = File.Create(Path.Combine(Path.GetTempPath(), "swt-e2e", "youtube_altyazi.png"));
                bmp.Encode(f, SKEncodedImageFormat.Png, 80);
            }
        }
        _out.WriteLine($"white={best}");
        Assert.True(best >= 300, $"YouTube altyazısı ekranda görünmüyor ({best})");
        p.Stop();
    }
}
