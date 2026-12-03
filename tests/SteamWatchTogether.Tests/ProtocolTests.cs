using SteamWatchTogether.Iptv;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.Tests;

public class ProtocolTests
{
    [Fact]
    public void Message_roundtrip_is_ascii_only()
    {
        var m = new SyncMessage
        {
            T = MsgType.Request, Cmd = Cmd.Load,
            Media = new MediaRef { Url = "http://h/series/u/p/1.mkv", Title = "Çalıkuşu – Şıklık ğüöİ 🎬", Kind = MediaKind.Episode, Season = 1, Episode = 2, Options = new() { ":http-user-agent=X" } },
            Index = 3
        };
        var s = m.Serialize();
        Assert.StartsWith("SWT1", s);
        Assert.All(s, ch => Assert.True(ch < 128, $"ASCII dışı karakter: {(int)ch}"));
        var back = SyncMessage.TryParse(s)!;
        Assert.Equal(m.Media!.Title, back.Media!.Title);
        Assert.Equal(MediaKind.Episode, back.Media.Kind);
        Assert.Equal(3, back.Index);
        Assert.Equal(":http-user-agent=X", back.Media.Options![0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("selam")]
    [InlineData("SWT1{bozuk")]
    [InlineData("SWT1")]
    public void Garbage_is_ignored(string payload) => Assert.Null(SyncMessage.TryParse(payload));

    [Fact]
    public void Fragmenter_splits_and_reassembles_large_payloads()
    {
        var f = new MessageFragmenter(100);
        var payload = string.Concat(Enumerable.Range(0, 1000).Select(i => (char)('a' + i % 26)));
        var parts = f.Split(payload).ToList();
        Assert.Equal(10, parts.Count);
        Assert.All(parts, p => Assert.True(p.Length < 140));

        var rx = new MessageFragmenter(100);
        // Ters sırada ve araya başka gönderenin mesajı girerek
        string? result = null;
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            Assert.Equal("kısa", rx.Accept("B", "kısa"));
            var r = rx.Accept("A", parts[i]);
            if (i > 0) Assert.Null(r); else result = r;
        }
        Assert.Equal(payload, result);
        // Yinelenen parça yeni mesaj oluşturmaz
        Assert.Null(rx.Accept("A", parts[0]));
    }

    [Fact]
    public void Fragmenter_keeps_senders_separate_and_rejects_malformed()
    {
        var f = new MessageFragmenter(10);
        var a = f.Split(new string('a', 25)).ToList();
        var b = f.Split(new string('b', 25)).ToList();
        var rx = new MessageFragmenter(10);
        Assert.Null(rx.Accept("x", a[0]));
        Assert.Null(rx.Accept("y", b[0]));
        Assert.Null(rx.Accept("x", a[1]));
        Assert.Null(rx.Accept("y", b[1]));
        Assert.Equal(new string('b', 25), rx.Accept("y", b[2]));
        Assert.Equal(new string('a', 25), rx.Accept("x", a[2]));
        Assert.Null(rx.Accept("x", "SWTF|1|5|3|bozuk"));
        Assert.Null(rx.Accept("x", "SWTF|eksik"));
    }

    [Fact]
    public void Big_queue_message_fits_steam_limit_after_fragmenting()
    {
        var q = Enumerable.Range(1, 400).Select(i => new MediaRef { Url = $"http://very-long-provider-domain.example.com:8080/series/username123/password456/{100000 + i}.mkv", Title = $"Uzun Dizi Adı S{i / 20 + 1:00}E{i % 20 + 1:00} - Bölüm başlığı", Kind = MediaKind.Episode }).ToList();
        var payload = new SyncMessage { T = MsgType.Queue, Queue = q }.Serialize();
        Assert.True(payload.Length > 4096);
        var f = new MessageFragmenter();
        var parts = f.Split(payload).ToList();
        Assert.All(parts, p => Assert.True(System.Text.Encoding.UTF8.GetByteCount(p) < 4000));
        var rx = new MessageFragmenter();
        string? full = null;
        foreach (var p in parts) full = rx.Accept("s", p) ?? full;
        Assert.Equal(400, SyncMessage.TryParse(full!)!.Queue!.Count);
    }

    [Fact]
    public void Steam_connect_lobby_arg_is_parsed()
    {
        Assert.Equal(109775241000000000UL, SteamService.ParseConnectLobby(new[] { "-x", "+connect_lobby", "109775241000000000" }));
        Assert.Null(SteamService.ParseConnectLobby(new[] { "+connect_lobby" }));
    }

    [Fact]
    public void App_options_parse()
    {
        var o = AppOptions.Parse(new[] { "--lan-host", "28000", "--name", "Ali", "--automation-port", "5000", "--no-steam" });
        Assert.Equal(28000, o.LanHostPort);
        Assert.Equal("Ali", o.Name);
        Assert.Equal(5000, o.AutomationPort);
        Assert.True(o.NoSteam);
        Assert.Equal(27515, AppOptions.Parse(new[] { "--lan-host" }).LanHostPort);
        Assert.Equal("1.2.3.4:5", AppOptions.Parse(new[] { "--lan-join", "1.2.3.4:5" }).LanJoin);
    }
}
