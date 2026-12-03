using SteamWatchTogether.Iptv;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Tests.Infra;

namespace SteamWatchTogether.Tests;

/// <summary>Senkronizasyon motorunun deterministik testleri (sahte saat, sahte oynatıcı, sıralı lobi).</summary>
public class SyncSessionTests
{
    private sealed class Peer
    {
        public required BusTransport T;
        public required FakePlayer P;
        public required SyncSession S;
        public readonly List<string> Chat = new();
        public readonly List<string> System = new();
    }

    private readonly TestClock _clock = new();
    private readonly Bus _bus = new();

    private Peer Add(string id, string name)
    {
        var t = _bus.Join(id, name);
        var p = new FakePlayer(_clock) { Name = name };
        var s = new SyncSession(t, p, () => _clock.Now);
        var peer = new Peer { T = t, P = p, S = s };
        s.ChatReceived += (n, txt) => peer.Chat.Add($"{n}: {txt}");
        s.SystemMessage += m => peer.System.Add(m);
        _bus.Pump();
        return peer;
    }

    private void Run(long ms, Peer[] peers, int step = 250)
    {
        for (long t = 0; t < ms; t += step)
        {
            _clock.Advance(step);
            foreach (var p in peers) p.S.Tick();
            _bus.Pump();
        }
    }

    private static MediaRef Movie(string id = "1", MediaKind k = MediaKind.Movie) => new() { Url = $"http://h/movie/u/p/{id}.mp4", Title = "Film " + id, Kind = k };
    private static List<MediaRef> Episodes(int n) => Enumerable.Range(1, n).Select(i => new MediaRef { Url = $"http://h/series/u/p/{i}.mkv", Title = $"S01E{i:00}", Kind = MediaKind.Episode, Season = 1, Episode = i }).ToList();

    [Fact]
    public void Host_load_reaches_all_guests()
    {
        var host = Add("h", "Host"); var g1 = Add("g1", "Ayşe"); var g2 = Add("g2", "Mehmet");
        host.S.Load(Movie());
        _bus.Pump();
        foreach (var p in new[] { host, g1, g2 })
        {
            Assert.Equal("http://h/movie/u/p/1.mp4", p.P.CurrentUrl);
            Assert.Equal(PlayerStatus.Playing, p.P.Status);
        }
        Assert.True(g1.S.State.Playing);
        Assert.Equal("Host", g1.S.State.LastActionBy);
    }

    [Fact]
    public void Guest_can_pause_play_seek_and_everyone_follows()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest"); var g2 = Add("g2", "Üçüncü");
        var all = new[] { host, g, g2 };
        host.S.Load(Movie());
        Run(10_000, all);

        g.S.Pause();
        Assert.Equal(PlayerStatus.Playing, g.P.Status); // kendi başına uygulamaz, otoriteyi bekler
        _bus.Pump();
        Assert.All(all, p => Assert.Equal(PlayerStatus.Paused, p.P.Status));
        Assert.Equal("Guest", host.S.State.LastActionBy);
        var pausedAt = host.P.PositionMs;
        Run(3000, all);
        Assert.All(all, p => Assert.InRange(p.P.PositionMs, pausedAt - 800, pausedAt + 800));

        g2.S.Seek(120_000);
        _bus.Pump();
        Assert.All(all, p => Assert.InRange(p.P.PositionMs, 119_000, 121_000));
        Assert.All(all, p => Assert.Equal(PlayerStatus.Paused, p.P.Status));

        g.S.Play();
        _bus.Pump();
        Assert.All(all, p => Assert.Equal(PlayerStatus.Playing, p.P.Status));
        Run(5000, all);
        Assert.All(all, p => Assert.InRange(p.P.PositionMs, 124_000, 126_500));
    }

    [Fact]
    public void Drift_is_corrected_but_small_jitter_is_ignored()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        var all = new[] { host, g };
        host.S.Load(Movie());
        Run(8000, all);
        int seeksBefore = g.P.SeekCount;
        g.P.Jitter(-900); // küçük sapma: dokunma
        Run(6000, all);
        Assert.Equal(seeksBefore, g.P.SeekCount);

        g.P.Jitter(-7000); // büyük sapma (takılma): düzelt
        Run(6000, all);
        Assert.True(g.P.SeekCount > seeksBefore);
        Assert.InRange(Math.Abs(g.P.PositionMs - host.P.PositionMs), 0, 1500);
    }

    [Fact]
    public void Late_joiner_gets_current_position()
    {
        var host = Add("h", "Host");
        host.S.Load(Movie());
        Run(30_000, new[] { host });
        var late = Add("late", "Geç Gelen");
        _bus.Pump();
        Assert.Equal(host.P.CurrentUrl, late.P.CurrentUrl);
        Assert.InRange(late.P.LastLoadStart, 29_000, 31_000);
        Run(3000, new[] { host, late });
        Assert.InRange(Math.Abs(late.P.PositionMs - host.P.PositionMs), 0, 1500);
    }

    [Fact]
    public void Late_joiner_while_paused_opens_paused()
    {
        var host = Add("h", "Host");
        host.S.Load(Movie());
        Run(5000, new[] { host });
        host.S.Pause();
        var late = Add("late", "Geç");
        _bus.Pump();
        Assert.True(late.P.LastLoadPaused);
        Assert.Equal(PlayerStatus.Paused, late.P.Status);
    }

    [Fact]
    public void Next_previous_and_auto_next_episode()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        var all = new[] { host, g };
        var eps = Episodes(4);
        g.S.Load(eps[0], eps, 0); // izleyici de yeni bölüm açabilir
        _bus.Pump();
        Assert.Equal(eps[0].Url, host.P.CurrentUrl);
        Assert.Equal(eps[0].Url, g.P.CurrentUrl);
        Assert.Equal("S01E02", g.S.State.NextTitle);
        Assert.Equal(4, g.S.Queue.Count);

        g.S.Next(); _bus.Pump();
        Assert.All(all, p => Assert.Equal(eps[1].Url, p.P.CurrentUrl));
        host.S.Previous(); _bus.Pump();
        Assert.All(all, p => Assert.Equal(eps[0].Url, p.P.CurrentUrl));
        g.S.JumpTo(2); _bus.Pump();
        Assert.All(all, p => Assert.Equal(eps[2].Url, p.P.CurrentUrl));

        // Bölüm biter -> otomatik sonraki
        host.P.SimulateEnd(); _bus.Pump();
        Assert.All(all, p => Assert.Equal(eps[3].Url, p.P.CurrentUrl));
        Assert.Equal("Otomatik", g.S.State.LastActionBy);

        // Son bölüm biter -> herkes durur
        host.P.SimulateEnd(); _bus.Pump();
        Assert.True(g.S.State.Stopped);
        Assert.Equal(PlayerStatus.Stopped, g.P.Status);

        // Sınırda Next işlem yapmaz
        host.S.Next(); _bus.Pump();
        Assert.True(g.S.State.Stopped);
    }

    [Fact]
    public void Auto_next_can_be_disabled()
    {
        var host = Add("h", "Host");
        host.S.AutoNext = false;
        var eps = Episodes(2);
        host.S.Load(eps[0], eps, 0);
        host.P.SimulateEnd(); _bus.Pump();
        Assert.True(host.S.State.Stopped);
        Assert.Equal(eps[0].Url, host.S.State.Media!.Url);
    }

    [Fact]
    public void Guest_finishing_early_does_not_restart_episode()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        host.P.LengthMs = g.P.LengthMs = 60_000;
        host.S.Load(Movie());
        Run(57_000, new[] { host, g });
        g.P.SimulateEnd();
        int loads = g.P.LoadCount;
        Run(2000, new[] { host, g });
        Assert.Equal(loads, g.P.LoadCount);
    }

    [Fact]
    public void Host_only_lock_blocks_guests()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        host.S.Load(Movie()); _bus.Pump();
        host.S.SetHostOnly(true); _bus.Pump();
        Assert.True(g.S.State.HostOnly);
        g.S.Pause(); _bus.Pump();
        Assert.Equal(PlayerStatus.Playing, host.P.Status);
        Assert.Equal(PlayerStatus.Playing, g.P.Status);
        g.S.Load(Movie("2")); _bus.Pump();
        Assert.Equal("http://h/movie/u/p/1.mp4", g.P.CurrentUrl);
        g.S.SetHostOnly(false); _bus.Pump(); // izleyici kilidi açamaz
        Assert.True(host.S.State.HostOnly);
        host.S.Pause(); _bus.Pump();
        Assert.Equal(PlayerStatus.Paused, g.P.Status);
        host.S.SetHostOnly(false); _bus.Pump();
        g.S.Play(); _bus.Pump();
        Assert.Equal(PlayerStatus.Playing, host.P.Status);
    }

    [Fact]
    public void Stop_and_play_again_restarts_for_everyone()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        host.S.Load(Movie()); Run(5000, new[] { host, g });
        g.S.Stop(); _bus.Pump();
        Assert.Equal(PlayerStatus.Stopped, host.P.Status);
        Assert.Equal(PlayerStatus.Stopped, g.P.Status);
        Assert.Null(g.P.CurrentUrl);
        g.S.Play(); _bus.Pump();
        Assert.Equal("http://h/movie/u/p/1.mp4", host.P.CurrentUrl);
        Assert.Equal("http://h/movie/u/p/1.mp4", g.P.CurrentUrl);
        Assert.Equal(PlayerStatus.Playing, g.P.Status);
    }

    [Fact]
    public void Authority_migrates_when_host_leaves()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest"); var g2 = Add("g2", "Diğer");
        var eps = Episodes(3);
        host.S.Load(eps[0], eps, 0);
        Run(20_000, new[] { host, g, g2 });
        host.S.Dispose();
        _bus.Leave(host.T);
        _bus.Pump();
        Assert.True(g.S.IsAuthority);
        Assert.Contains(g.System, m => m.Contains("kontrol artık sizde"));
        Run(3000, new[] { g, g2 });
        // Yeni otorite durumu yayınlıyor, kuyruk korunuyor
        g2.S.Pause(); _bus.Pump();
        Assert.Equal(PlayerStatus.Paused, g.P.Status);
        Assert.Equal(PlayerStatus.Paused, g2.P.Status);
        g2.S.Next(); _bus.Pump();
        Assert.Equal(eps[1].Url, g.P.CurrentUrl);
        Assert.Equal(eps[1].Url, g2.P.CurrentUrl);
    }

    [Fact]
    public void Live_stream_ignores_seek_and_reconnects_after_drop()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        var live = new MediaRef { Url = "http://h/live/u/p/7.ts", Title = "Kanal 7", Kind = MediaKind.Live };
        host.S.Load(live); _bus.Pump();
        g.S.Seek(50_000); _bus.Pump();
        Assert.Equal(0, host.P.SeekCount);
        int loads = host.P.LoadCount;
        host.P.Status = PlayerStatus.Ended; // yayın koptu
        Run(7000, new[] { host, g });
        Assert.True(host.P.LoadCount > loads);
        Assert.Equal(PlayerStatus.Playing, host.P.Status);
        // İzleyici canlıda sapma düzeltmesi yapmaz
        Assert.Equal(0, g.P.SeekCount);
    }

    [Fact]
    public void Guest_recovers_from_error()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        host.S.Load(Movie()); Run(3000, new[] { host, g });
        int loads = g.P.LoadCount;
        g.P.Status = PlayerStatus.Error;
        Run(8000, new[] { host, g });
        Assert.True(g.P.LoadCount > loads);
        Assert.Equal(PlayerStatus.Playing, g.P.Status);
        Assert.InRange(Math.Abs(g.P.PositionMs - host.P.PositionMs), 0, 2000);
    }

    [Fact]
    public void Stale_and_duplicate_states_are_ignored()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        host.S.Load(Movie("1")); _bus.Pump();
        host.S.Load(Movie("2")); _bus.Pump();
        var stale = new SyncMessage { T = MsgType.State, State = new PlaybackState { Authority = "h", Seq = 1, Media = Movie("1"), Playing = true, Stopped = false } };
        g.T.GetType(); // aynı otoriteden eski sıra numarası
        _bus.Enqueue("h", "Host", stale.Serialize());
        _bus.Pump();
        Assert.Equal("http://h/movie/u/p/2.mp4", g.P.CurrentUrl);
        // Otorite olmayan birinden gelen sahte durum
        var fake = new SyncMessage { T = MsgType.State, State = new PlaybackState { Authority = "x", Seq = 999, Media = Movie("9"), Playing = true, Stopped = false } };
        _bus.Enqueue("x", "Saldırgan", fake.Serialize());
        _bus.Pump();
        Assert.Equal("http://h/movie/u/p/2.mp4", g.P.CurrentUrl);
    }

    [Fact]
    public void Chat_is_delivered_to_everyone()
    {
        var host = Add("h", "Host"); var g = Add("g", "Guest");
        g.S.SendChat("  Merhaba, başlıyor muyuz? 🍿 ");
        g.S.SendChat("   ");
        _bus.Pump();
        Assert.Equal(new[] { "Guest: Merhaba, başlıyor muyuz? 🍿" }, host.Chat);
        Assert.Equal(new[] { "Guest: Merhaba, başlıyor muyuz? 🍿" }, g.Chat);
    }

    [Fact]
    public void Adopt_continues_previous_solo_playback()
    {
        var host = Add("h", "Host");
        var eps = Episodes(3);
        var prev = new PlaybackState { Media = eps[1], Playing = true, Stopped = false, PositionMs = 42_000, QueueIndex = 1 };
        host.P.Load(eps[1], 42_000, false);
        host.S.Adopt(prev, eps);
        var g = Add("g", "Guest");
        _bus.Pump();
        Assert.Equal(eps[1].Url, g.P.CurrentUrl);
        Assert.InRange(g.P.LastLoadStart, 41_000, 43_000);
        Assert.Equal("S01E03", g.S.State.NextTitle);
    }

    [Fact]
    public void Randomized_command_storm_converges()
    {
        var rnd = new Random(1234);
        var peers = new[] { Add("h", "Host"), Add("a", "A"), Add("b", "B"), Add("c", "C") };
        var eps = Episodes(6);
        peers[1].S.Load(eps[0], eps, 0);
        Run(2000, peers);
        for (int i = 0; i < 300; i++)
        {
            var p = peers[rnd.Next(peers.Length)];
            switch (rnd.Next(7))
            {
                case 0: p.S.Pause(); break;
                case 1: p.S.Play(); break;
                case 2: p.S.Seek(rnd.Next(0, 500_000)); break;
                case 3: p.S.Next(); break;
                case 4: p.S.Previous(); break;
                case 5: p.P.Jitter(rnd.Next(-5000, 5000)); break;
                case 6: p.S.SendChat("x" + i); break;
            }
            if (rnd.Next(3) == 0) _bus.Pump();
            Run(rnd.Next(1, 4) * 250, peers);
        }
        _bus.Pump();
        Run(12_000, peers);
        var h = peers[0];
        foreach (var p in peers.Skip(1))
        {
            Assert.Equal(h.S.State.Media?.Url, p.P.CurrentUrl);
            Assert.Equal(h.P.Status, p.P.Status);
            Assert.InRange(Math.Abs(p.P.PositionMs - h.P.PositionMs), 0, 2500);
        }
    }
}
