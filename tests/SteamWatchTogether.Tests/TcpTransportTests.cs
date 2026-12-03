using System.Collections.Concurrent;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.Tests;

public class TcpTransportTests
{
    private static async Task Until(Func<bool> cond, int timeoutMs = 5000, string? what = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Beklenen koşul oluşmadı: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Host_relays_to_all_including_sender_and_tracks_members()
    {
        using var host = new TcpHostTransport("Host", 0, null, loopbackOnly: true);
        var hostRx = new ConcurrentQueue<string>();
        host.MessageReceived += (id, n, p) => hostRx.Enqueue($"{n}:{p}");
        var notices = new ConcurrentQueue<string>();
        host.Notice += notices.Enqueue;

        using var a = await TcpClientTransport.ConnectAsync($"127.0.0.1:{host.Port}", "Ayşe");
        using var b = await TcpClientTransport.ConnectAsync($"127.0.0.1:{host.Port}", "Burak");
        var aRx = new ConcurrentQueue<string>(); a.MessageReceived += (id, n, p) => aRx.Enqueue($"{n}:{p}");
        var bRx = new ConcurrentQueue<string>(); b.MessageReceived += (id, n, p) => bRx.Enqueue($"{n}:{p}");

        await Until(() => host.Members.Count == 3 && a.Members.Count == 3 && b.Members.Count == 3, what: "3 üye");
        Assert.Equal(host.LocalId, a.AuthorityId);
        Assert.True(host.IsAuthority);
        Assert.False(a.IsAuthority);
        Assert.Contains(a.Members, m => m.Name == "Burak");

        a.Broadcast("merhaba çğüş");
        host.Broadcast("host mesajı");
        await Until(() => aRx.Count == 2 && bRx.Count == 2 && hostRx.Count == 2, what: "mesaj teslimi");
        Assert.Contains("Ayşe:merhaba çğüş", bRx);
        Assert.Contains("Ayşe:merhaba çğüş", aRx); // kendine yankı
        Assert.Contains("Host:host mesajı", aRx);

        // Büyük mesaj
        var big = new string('x', 200_000);
        b.Broadcast(big);
        await Until(() => aRx.Any(m => m.Length > 100_000), what: "büyük mesaj");

        // Ayrılma
        b.Dispose();
        await Until(() => host.Members.Count == 2 && a.Members.Count == 2, what: "ayrılma");
        Assert.Contains(notices, n => n.Contains("ayrıldı"));
    }

    [Fact]
    public async Task Client_gets_disconnected_event_when_host_closes()
    {
        var host = new TcpHostTransport("Host", 0, null, loopbackOnly: true);
        using var a = await TcpClientTransport.ConnectAsync($"127.0.0.1:{host.Port}", "A");
        string? reason = null;
        a.Disconnected += r => reason = r;
        await Until(() => a.Members.Count == 2);
        host.Dispose();
        await Until(() => reason != null, what: "kopma bildirimi");
    }

    [Fact]
    public async Task Bad_address_fails_fast_with_message()
    {
        await Assert.ThrowsAsync<FormatException>(() => TcpClientTransport.ConnectAsync("bozukadres", "x"));
        await Assert.ThrowsAnyAsync<Exception>(() => TcpClientTransport.ConnectAsync("127.0.0.1:1", "x", null, 2000));
    }

    [Fact]
    public async Task Sync_sessions_work_over_real_tcp()
    {
        using var hostT = new TcpHostTransport("Host", 0, null, loopbackOnly: true);
        using var gT = await TcpClientTransport.ConnectAsync($"127.0.0.1:{hostT.Port}", "Guest");
        var clock = new Infra.TestClock();
        var hp = new Infra.FakePlayer(clock); var gp = new Infra.FakePlayer(clock);
        using var hs = new SyncSession(hostT, hp, () => clock.Now);
        using var gs = new SyncSession(gT, gp, () => clock.Now);
        await Until(() => gT.Members.Count == 2);

        gs.Load(new MediaRef { Url = "http://x/movie/1.mp4", Title = "Film", Kind = Iptv.MediaKind.Movie });
        await Until(() => gp.CurrentUrl == "http://x/movie/1.mp4" && hp.CurrentUrl == gp.CurrentUrl, what: "yükleme");
        gs.Pause();
        await Until(() => hp.Status == Playback.PlayerStatus.Paused && gp.Status == Playback.PlayerStatus.Paused, what: "duraklatma");
        hs.SendChat("selam");
        string? got = null; gs.ChatReceived += (n, t) => got = $"{n}:{t}";
        gs.SendChat("as");
        await Until(() => got == "Guest:as", what: "sohbet");
    }
}
