using System.Runtime.InteropServices;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Tests.Infra;
using SteamWatchTogether.Voice;

namespace SteamWatchTogether.Tests;

public class RoomCodeTests
{
    [Fact]
    public void Generated_codes_are_valid_and_unambiguous()
    {
        var seen = new HashSet<string>();
        for (int i = 0; i < 2000; i++)
        {
            var c = RoomCode.Generate();
            Assert.Equal(6, c.Length);
            Assert.True(RoomCode.IsValid(c), c);
            Assert.DoesNotContain('0', c); Assert.DoesNotContain('O', c);
            Assert.DoesNotContain('1', c); Assert.DoesNotContain('I', c); Assert.DoesNotContain('L', c);
            seen.Add(c);
        }
        Assert.True(seen.Count > 1990, "kodlar yeterince rastgele değil");
    }

    [Theory]
    [InlineData("k7m2qx", "K7M2QX")]
    [InlineData("  K7M 2QX ", "K7M2QX")]
    [InlineData("k7m-2qx", "K7M2QX")]
    [InlineData("#K7M_2QX", "K7M2QX")]
    [InlineData("abcdef", "ABCDEF")]
    [InlineData("109775242222222222", "109775242222222222")]
    public void Normalize_handles_user_input(string input, string expected) => Assert.Equal(expected, RoomCode.Normalize(input));

    [Fact]
    public void Turkish_lowercase_i_maps_to_ascii()
    {
        // Türkçe klavyede küçük 'ı' ve 'i' girilebilir; alfabe dışı olsa da normalize ASCII 'I' üretmeli
        Assert.Equal("ABIIDE", RoomCode.Normalize("abıide"));
        Assert.False(RoomCode.IsValid("ABIIDE")); // I alfabede yok → geçersiz, kullanıcıya hata gösterilir
    }

    [Fact]
    public void Lobby_ids_are_recognized()
    {
        Assert.True(RoomCode.IsLobbyId("109775242222222222", out var id));
        Assert.Equal(109775242222222222UL, id);
        Assert.False(RoomCode.IsLobbyId("K7M2QX", out _));
        Assert.False(RoomCode.IsLobbyId("12345", out _));
    }

    [Fact]
    public void Pretty_splits_code() { Assert.Equal("K7M 2QX", RoomCode.Pretty("K7M2QX")); Assert.Equal("127.0.0.1:5", RoomCode.Pretty("127.0.0.1:5")); }
}

[Collection("vlc")]
public class VideoSinkTests : IDisposable
{
    private readonly FakeIptvServer _srv = new();
    public void Dispose() => _srv.Dispose();

    [Fact]
    public async Task Vlc_renders_frames_into_bgra_buffer()
    {
        using var sink = new VideoFrameSink();
        using var p = new VlcPlayerController(headless: false, sink: sink) { Mute = true };
        p.Load(new MediaRef { Url = $"{_srv.BaseUrl}/movie/demo/p%40ss%20word/201.avi", Title = "Film", Kind = MediaKind.Movie }, 0, false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sink.FrameNumber < 10 && sw.ElapsedMilliseconds < 15000) await Task.Delay(100);
        Assert.True(sink.FrameNumber >= 10, $"kare gelmedi ({sink.FrameNumber})");
        Assert.True(sink.Width > 0 && sink.Height > 0);
        Assert.Equal(0, sink.Width % 2);

        var buf = Marshal.AllocHGlobal(sink.Width * sink.Height * 4);
        try
        {
            Assert.True(sink.CopyTo(buf, sink.Width * 4, sink.Width, sink.Height));
            var bytes = new byte[sink.Width * sink.Height * 4];
            Marshal.Copy(buf, bytes, 0, bytes.Length);
            // Test videosu renkli/hareketli: karede siyah olmayan piksel olmalı
            int nonBlack = 0;
            for (int i = 0; i < bytes.Length; i += 4) if (bytes[i] + bytes[i + 1] + bytes[i + 2] > 60) nonBlack++;
            Assert.True(nonBlack > bytes.Length / 4 / 10, $"kare boş görünüyor ({nonBlack} px)");
            Assert.False(sink.CopyTo(buf, sink.Width * 4, sink.Width + 2, sink.Height)); // boyut uyuşmazlığı reddedilir
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    [Fact]
    public void Sink_caps_resolution()
    {
        using var sink = new VideoFrameSink { MaxWidth = 640, MaxHeight = 360 };
        Assert.Equal(640, sink.MaxWidth);
    }
}

public class VoiceOutputTests
{
    [Fact]
    public void OpenAl_plays_pcm_without_errors()
    {
        OpenAlOutput o;
        try { o = new OpenAlOutput(); }
        catch (InvalidOperationException) { return; } // ses aygıtı yoksa (CI) atla
        using (o)
        {
            // 0.5 sn 440 Hz sinüs, 20 ms'lik paketler halinde (Steam Voice'un verdiği gibi)
            const int rate = 24000;
            for (int pkt = 0; pkt < 25; pkt++)
            {
                var pcm = new byte[rate / 50 * 2];
                for (int i = 0; i < pcm.Length / 2; i++)
                {
                    short v = (short)(Math.Sin(2 * Math.PI * 440 * (pkt * rate / 50 + i) / rate) * 3000);
                    pcm[i * 2] = (byte)v; pcm[i * 2 + 1] = (byte)(v >> 8);
                }
                o.Queue("1", pcm, pcm.Length, rate);
                o.Queue("2", pcm, pcm.Length, rate); // ikinci konuşmacı: ayrı kaynak
                o.Recycle();
            }
            o.SetGain(0.5f);
        }
    }
}
