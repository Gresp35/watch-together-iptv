using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.Tests.Infra;

public sealed class TestClock { public long Now; public void Advance(long ms) => Now += ms; }

/// <summary>Sırayla teslim eden bellek içi "lobi" (Steam lobi sohbetini taklit eder: gönderen dahil herkese).</summary>
public sealed class Bus
{
    private readonly Queue<(string from, string name, string payload)> _q = new();
    public readonly List<BusTransport> Members = new();
    public string OwnerId = "";
    public int Delivered;

    public BusTransport Join(string id, string name)
    {
        var t = new BusTransport(this, id, name);
        Members.Add(t);
        if (OwnerId == "") OwnerId = id;
        foreach (var m in Members) m.FireMembersChanged();
        return t;
    }

    public void Leave(BusTransport t)
    {
        Members.Remove(t);
        if (OwnerId == t.LocalId) OwnerId = Members.FirstOrDefault()?.LocalId ?? "";
        foreach (var m in Members) m.FireMembersChanged();
    }

    public void Enqueue(string from, string name, string payload) => _q.Enqueue((from, name, payload));

    /// <summary>Kuyruk boşalana kadar teslim eder.</summary>
    public void Pump(int max = 10_000)
    {
        while (_q.Count > 0 && max-- > 0)
        {
            var (from, name, payload) = _q.Dequeue();
            foreach (var m in Members.ToList()) m.Deliver(from, name, payload);
            Delivered++;
        }
    }
}

public sealed class BusTransport : ISyncTransport
{
    private readonly Bus _bus;
    public BusTransport(Bus bus, string id, string name) { _bus = bus; LocalId = id; LocalName = name; }
    public string Kind => "Bus";
    public string LocalId { get; }
    public string LocalName { get; }
    public bool IsAuthority => _bus.OwnerId == LocalId;
    public string AuthorityId => _bus.OwnerId;
    public IReadOnlyList<Member> Members => _bus.Members.Select(m => new Member(m.LocalId, m.LocalName, m.IsAuthority)).ToList();
    public string SessionCode => "bus";
    public event Action<string, string, string>? MessageReceived;
    public event Action? MembersChanged;
#pragma warning disable CS0067
    public event Action<string>? Notice;
    public event Action<string>? Disconnected;
#pragma warning restore CS0067
    public readonly List<string> Sent = new();
    public void Broadcast(string payload) { Sent.Add(payload); _bus.Enqueue(LocalId, LocalName, payload); }
    public void Poll() { }
    internal void Deliver(string from, string name, string p) => MessageReceived?.Invoke(from, name, p);
    internal void FireMembersChanged() => MembersChanged?.Invoke();
    public void Dispose() { }
}

/// <summary>Saat tabanlı sahte oynatıcı.</summary>
public sealed class FakePlayer : IPlayerController
{
    private readonly TestClock _clock;
    private long _basePos, _baseTime;
    public FakePlayer(TestClock clock) { _clock = clock; }

    public string? CurrentUrl { get; private set; }
    public PlayerStatus Status { get; set; } = PlayerStatus.Idle;
    public long LengthMs { get; set; } = 600_000;
    public bool IsSeekable => Status is PlayerStatus.Playing or PlayerStatus.Paused;
    public bool AutoOpen = true;
    public int LoadCount, SeekCount, PlayCount, PauseCount, StopCount;
    public long LastLoadStart;
    public bool LastLoadPaused;
    public string Name = "";

    public long PositionMs => Status == PlayerStatus.Playing ? Math.Min(LengthMs, _basePos + (_clock.Now - _baseTime)) : _basePos;

    private void Freeze() { _basePos = PositionMs; _baseTime = _clock.Now; }

    public void Load(MediaRef media, long startMs, bool paused)
    {
        LoadCount++; LastLoadStart = startMs; LastLoadPaused = paused;
        CurrentUrl = media.Url;
        _basePos = startMs; _baseTime = _clock.Now;
        Status = AutoOpen ? (paused ? PlayerStatus.Paused : PlayerStatus.Playing) : PlayerStatus.Opening;
    }
    public void FinishOpening(bool paused = false) { _baseTime = _clock.Now; Status = paused ? PlayerStatus.Paused : PlayerStatus.Playing; }
    public void Play() { PlayCount++; Freeze(); Status = PlayerStatus.Playing; }
    public void Pause() { PauseCount++; Freeze(); Status = PlayerStatus.Paused; }
    public void Stop() { StopCount++; CurrentUrl = null; Status = PlayerStatus.Stopped; _basePos = 0; }
    public void Seek(long ms) { SeekCount++; _basePos = ms; _baseTime = _clock.Now; }

    /// <summary>Konumu dışarıdan kaydır (ağ takılması / sapma benzetimi).</summary>
    public void Jitter(long deltaMs) { Freeze(); _basePos += deltaMs; }

    public event Action? Ended;
#pragma warning disable CS0067
    public event Action<string>? Error;
#pragma warning restore CS0067
    public void SimulateEnd() { Freeze(); Status = PlayerStatus.Ended; Ended?.Invoke(); }
}
