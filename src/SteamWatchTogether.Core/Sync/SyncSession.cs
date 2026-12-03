using System.Diagnostics;
using SteamWatchTogether.Playback;

namespace SteamWatchTogether.Sync;

/// <summary>
/// Birlikte izleme senkronizasyon motoru.
/// Model: lobi sahibi (otorite) tek doğruluk kaynağıdır. Herkes komut isteği (Request) gönderir; otorite uygular ve
/// sıra numaralı durum (State) yayınlar. İzleyiciler durumu uygular, sapmayı (drift) periyodik olarak düzeltir.
/// Otorite ayrılırsa yeni lobi sahibi son bilinen durumu devralır.
/// </summary>
public sealed class SyncSession : IDisposable
{
    private readonly ISyncTransport _t;
    private readonly IPlayerController _p;
    private readonly Func<long> _now;
    private readonly object _gate = new();

    private PlaybackState _state = new();
    private long _stateReceivedAt;
    private List<MediaRef> _queue = new();
    private long _lastHeartbeat = long.MinValue / 2;
    private long _lastCorrection = long.MinValue / 2;
    private long _lastReload = long.MinValue / 2;
    private string? _lastAuthority;
    private bool _wasAuthority;
    private bool _disposed;

    public bool AutoNext { get; set; } = true;
    public int DriftThresholdMs { get; set; } = 2000;
    public int PausedDriftThresholdMs { get; set; } = 800;
    public int HeartbeatIntervalMs { get; set; } = 2000;
    public int CorrectionCooldownMs { get; set; } = 4000;
    public int ReloadCooldownMs { get; set; } = 5000;

    public ISyncTransport Transport => _t;
    public bool IsAuthority => _t.IsAuthority;
    public PlaybackState State { get { lock (_gate) return _state.Clone(); } }
    public IReadOnlyList<MediaRef> Queue { get { lock (_gate) return _queue.ToList(); } }

    public event Action<PlaybackState>? StateChanged;
    public event Action<string, string>? ChatReceived;
    public event Action<string>? SystemMessage;

    public SyncSession(ISyncTransport transport, IPlayerController player, Func<long>? nowMs = null)
    {
        _t = transport;
        _p = player;
        var sw = Stopwatch.StartNew();
        _now = nowMs ?? (() => sw.ElapsedMilliseconds);
        _wasAuthority = _t.IsAuthority;
        if (_t.IsAuthority) _state.Authority = _t.LocalId;
        _t.MessageReceived += OnMessage;
        _t.MembersChanged += OnMembersChanged;
        _t.Notice += OnNotice;
        _p.Ended += OnPlayerEnded;
    }

    /// <summary>Yeni kurulan oturumda (biz otoriteyken) önceki oturumdaki oynatmayı devam ettirir.</summary>
    public void Adopt(PlaybackState previous, IEnumerable<MediaRef> queue)
    {
        lock (_gate)
        {
            if (!_t.IsAuthority) return;
            _state = previous.Clone();
            _state.Authority = _t.LocalId;
            _state.LastAction = null; _state.LastActionBy = null;
            _queue = queue.ToList();
            BroadcastQueue();
            PublishState();
        }
    }

    // ───────────────────────── Yerel kullanıcı komutları ─────────────────────────

    public void Load(MediaRef media, IList<MediaRef>? queue = null, int index = -1)
    {
        List<MediaRef>? q = queue?.Take(400).ToList();
        if (q != null && index >= q.Count) index = q.Count - 1;
        Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Load, Media = media, Queue = q, Index = index });
    }
    public void Play() => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Play });
    public void Pause() => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Pause, Pos = SafePos() });
    public void TogglePause() { if (State.Playing) Pause(); else Play(); }
    public void Seek(long ms) => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Seek, Pos = Math.Max(0, ms) });
    public void SeekRelative(long deltaMs) => Seek(SafePos() + deltaMs);
    public void Stop() => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Stop });
    public void Next() => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Next });
    public void Previous() => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Prev });
    public void JumpTo(int index) => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.QueueJump, Index = index });
    public void SetHostOnly(bool on) => Request(new SyncMessage { T = MsgType.Request, Cmd = Cmd.HostOnly, Flag = on });

    public void SendChat(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return;
        if (text.Length > 1000) text = text[..1000];
        _t.Broadcast(new SyncMessage { T = MsgType.Chat, Text = text }.Serialize());
    }

    private long SafePos() { try { return _p.PositionMs; } catch { return 0; } }

    private void Request(SyncMessage m)
    {
        if (_disposed) return;
        if (_t.IsAuthority) { lock (_gate) HandleRequest(m, _t.LocalId, _t.LocalName); }
        else _t.Broadcast(m.Serialize());
    }

    // ───────────────────────── Ağdan gelen mesajlar ─────────────────────────

    private void OnMessage(string senderId, string senderName, string payload)
    {
        if (_disposed) return;
        var m = SyncMessage.TryParse(payload);
        if (m == null) return;
        switch (m.T)
        {
            case MsgType.Chat:
                if (!string.IsNullOrEmpty(m.Text)) ChatReceived?.Invoke(senderName, m.Text!);
                break;
            case MsgType.Request:
                // Otorite kendi isteklerini zaten doğrudan uyguladı; yankıyı yok say.
                if (_t.IsAuthority && senderId != _t.LocalId) lock (_gate) HandleRequest(m, senderId, senderName);
                break;
            case MsgType.State:
                if (senderId != _t.LocalId && m.State != null) lock (_gate) ApplyRemoteState(m.State);
                break;
            case MsgType.Queue:
                if (senderId != _t.LocalId && m.Queue != null) lock (_gate) _queue = m.Queue;
                break;
        }
    }

    private void OnMembersChanged()
    {
        if (_disposed) return;
        lock (_gate)
        {
            CheckAuthorityChange();
            // Yeni katılanlar hemen güncel durumu ve kuyruğu alsın
            if (_t.IsAuthority) { BroadcastQueue(); PublishState(); }
        }
    }

    private void OnNotice(string s) => SystemMessage?.Invoke(s);

    // ───────────────────────── Otorite mantığı ─────────────────────────

    private void HandleRequest(SyncMessage m, string byId, string byName)
    {
        bool isLocal = byId == _t.LocalId;
        if (_state.HostOnly && !isLocal && m.Cmd != Cmd.HostOnly)
        {
            PublishState(); // isteyenin arayüzü geri senkronlansın
            return;
        }
        switch (m.Cmd)
        {
            case Cmd.Load:
                if (m.Media == null || string.IsNullOrWhiteSpace(m.Media.Url)) return;
                if (m.Queue != null)
                {
                    _queue = m.Queue;
                    _state.QueueIndex = m.Index;
                    BroadcastQueue();
                }
                else
                {
                    _state.QueueIndex = _queue.FindIndex(q => q.Url == m.Media.Url);
                }
                DoLoad(m.Media, 0);
                break;
            case Cmd.Play:
                if (_state.Media == null) return;
                if (_state.Stopped || _p.Status is PlayerStatus.Stopped or PlayerStatus.Ended or PlayerStatus.Idle or PlayerStatus.Error)
                    DoLoad(_state.Media, _state.Stopped ? 0 : _state.PositionMs);
                else { _p.Play(); _state.Playing = true; }
                break;
            case Cmd.Pause:
                if (_state.Media == null || _state.Stopped) return;
                if (_p.IsSeekable && _p.CurrentUrl == _state.Media.Url) _state.PositionMs = _p.PositionMs;
                _p.Pause();
                _state.Playing = false;
                break;
            case Cmd.Seek:
                if (_state.Media == null || _state.Stopped || _state.Media.IsLive) return;
                var target = m.Pos;
                if (_state.LengthMs > 0) target = Math.Min(target, Math.Max(0, _state.LengthMs - 1000));
                _p.Seek(target);
                _state.PositionMs = target;
                _lastCorrection = _now();
                break;
            case Cmd.Stop:
                _p.Stop();
                _state.Stopped = true; _state.Playing = false; _state.PositionMs = 0;
                break;
            case Cmd.Next:
                if (_state.QueueIndex + 1 >= _queue.Count) return;
                _state.QueueIndex++;
                DoLoad(_queue[_state.QueueIndex], 0);
                break;
            case Cmd.Prev:
                if (_state.QueueIndex - 1 < 0 || _queue.Count == 0) return;
                _state.QueueIndex--;
                DoLoad(_queue[_state.QueueIndex], 0);
                break;
            case Cmd.QueueJump:
                if (m.Index < 0 || m.Index >= _queue.Count) return;
                _state.QueueIndex = m.Index;
                DoLoad(_queue[m.Index], 0);
                break;
            case Cmd.HostOnly:
                if (!isLocal) return;
                _state.HostOnly = m.Flag;
                break;
            default:
                return;
        }
        _state.LastActionBy = byName;
        _state.LastAction = m.Cmd;
        PublishState();
    }

    private void DoLoad(MediaRef media, long startMs)
    {
        _state.Media = media;
        _state.Stopped = false;
        _state.Playing = true;
        _state.PositionMs = media.IsLive ? 0 : startMs;
        _state.LengthMs = 0;
        _p.Load(media, _state.PositionMs, paused: false);
        _lastReload = _now();
        _lastCorrection = _now();
    }

    private void BroadcastQueue()
    {
        _t.Broadcast(new SyncMessage { T = MsgType.Queue, Queue = _queue }.Serialize());
    }

    private void PublishState()
    {
        if (!_t.IsAuthority) return;
        _state.Authority = _t.LocalId;
        _state.Seq++;
        if (_state.Media != null && !_state.Stopped && !_state.Media.IsLive && _p.CurrentUrl == _state.Media.Url && _p.IsSeekable)
        {
            _state.PositionMs = _p.PositionMs;
            var len = _p.LengthMs;
            if (len > 0) _state.LengthMs = len;
        }
        _state.QueueCount = _queue.Count;
        _state.NextTitle = _state.QueueIndex >= 0 && _state.QueueIndex + 1 < _queue.Count ? _queue[_state.QueueIndex + 1].Title : null;
        _t.Broadcast(new SyncMessage { T = MsgType.State, State = _state.Clone() }.Serialize());
        _lastHeartbeat = _now();
        StateChanged?.Invoke(_state.Clone());
    }

    private void OnPlayerEnded()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (!_t.IsAuthority || _state.Media == null || _state.Stopped) return;
            if (_state.Media.IsLive) return; // canlı yayın koptu: Tick yeniden bağlanır
            if (AutoNext && _state.QueueIndex >= 0 && _state.QueueIndex + 1 < _queue.Count)
            {
                HandleRequest(new SyncMessage { T = MsgType.Request, Cmd = Cmd.Next }, _t.LocalId, "Otomatik");
                return;
            }
            _state.Stopped = true; _state.Playing = false;
            _state.LastAction = "ended"; _state.LastActionBy = null;
            PublishState();
        }
    }

    // ───────────────────────── İzleyici mantığı ─────────────────────────

    private void ApplyRemoteState(PlaybackState s)
    {
        if (s.Authority == _lastAuthority && s.Seq <= _state.Seq) return; // eski/yinelenen
        // Eski otoriteden gecikmiş mesaj: yalnızca transport bu kişiyi otorite olarak görüyorsa kabul et
        if (!string.IsNullOrEmpty(_t.AuthorityId) && s.Authority != _t.AuthorityId) return;
        _lastAuthority = s.Authority;
        _state = s;
        _stateReceivedAt = _now();

        if (s.Stopped || s.Media == null)
        {
            if (_p.Status is not (PlayerStatus.Stopped or PlayerStatus.Idle or PlayerStatus.Ended)) _p.Stop();
        }
        else if (_p.CurrentUrl != s.Media.Url)
        {
            ReloadFromState(s, 0);
        }
        else
        {
            if (s.Playing && _p.Status == PlayerStatus.Paused) _p.Play();
            else if (!s.Playing && _p.Status is PlayerStatus.Playing or PlayerStatus.Buffering) _p.Pause();
            else if (s.Playing && _p.Status is PlayerStatus.Stopped or PlayerStatus.Idle or PlayerStatus.Error or PlayerStatus.Ended)
                MaybeRecover(s, 0);
            CorrectDrift(s, 0);
        }
        StateChanged?.Invoke(_state.Clone());
    }

    private void ReloadFromState(PlaybackState s, long elapsed)
    {
        var media = s.Media!;
        long start = media.IsLive ? 0 : s.PositionMs + (s.Playing ? elapsed : 0);
        _p.Load(media, start, paused: !s.Playing);
        _lastReload = _now();
        _lastCorrection = long.MinValue / 2;
        _postLoadAlign = !media.IsLive;
    }

    /// <summary>Yeniden yükleme sonrası (açılış gecikmesini telafi için) bir kez daha sıkı hizalama yapılır.</summary>
    private bool _postLoadAlign;

    private void MaybeRecover(PlaybackState s, long elapsed)
    {
        if (_now() - _lastReload < ReloadCooldownMs) return;
        // VOD sonuna yetiştiysek (otoriteden önce bittiysek) tekrar açma
        if (!s.Media!.IsLive && s.LengthMs > 0 && s.PositionMs + elapsed >= s.LengthMs - 5000) return;
        ReloadFromState(s, elapsed);
    }

    private void CorrectDrift(PlaybackState s, long elapsed)
    {
        if (s.Media == null || s.Media.IsLive || s.Stopped) return;
        if (!_p.IsSeekable || _p.CurrentUrl != s.Media.Url) return;
        long now = _now();
        if (now - _lastCorrection < CorrectionCooldownMs) return;
        long expected = s.PositionMs + (s.Playing ? elapsed : 0);
        if (s.LengthMs > 0 && expected > s.LengthMs) return;
        long diff = Math.Abs(_p.PositionMs - expected);
        int threshold = s.Playing ? DriftThresholdMs : PausedDriftThresholdMs;
        if (_postLoadAlign && _p.PositionMs > 0)
        {
            // Açıldıktan hemen sonra bir kerelik daha sıkı eşik (açılış gecikmesi ~1-2 sn olabilir)
            _postLoadAlign = false;
            threshold = Math.Min(threshold, 700);
            if (s.Playing && diff > threshold) expected += 300; // sarma süresini telafi
        }
        if (diff > threshold)
        {
            _p.Seek(expected);
            _lastCorrection = now;
        }
    }

    private void CheckAuthorityChange()
    {
        bool isAuth = _t.IsAuthority;
        if (isAuth && !_wasAuthority)
        {
            _wasAuthority = true;
            _state.Authority = _t.LocalId;
            _lastAuthority = _t.LocalId;
            SystemMessage?.Invoke("Oturum yöneticisi ayrıldı; kontrol artık sizde.");
            BroadcastQueue();
            PublishState();
        }
        else if (!isAuth) _wasAuthority = false;
    }

    /// <summary>~250-500 ms'de bir çağrılır (UI zamanlayıcısı).</summary>
    public void Tick()
    {
        if (_disposed) return;
        try { _t.Poll(); } catch { }
        lock (_gate)
        {
            CheckAuthorityChange();
            long now = _now();
            if (_t.IsAuthority)
            {
                // Canlı yayın koptuysa yeniden bağlan
                if (_state.Media != null && !_state.Stopped && _state.Playing &&
                    _p.Status is PlayerStatus.Ended or PlayerStatus.Error or PlayerStatus.Stopped &&
                    _state.Media.IsLive && now - _lastReload > ReloadCooldownMs)
                {
                    DoLoad(_state.Media, 0);
                    PublishState();
                }
                else if (now - _lastHeartbeat >= HeartbeatIntervalMs) PublishState();
            }
            else if (_state.Media != null && !_state.Stopped && _lastAuthority != null)
            {
                long elapsed = now - _stateReceivedAt;
                if (_p.CurrentUrl != _state.Media.Url) { if (now - _lastReload > ReloadCooldownMs) ReloadFromState(_state, elapsed); }
                else if (_state.Playing && _p.Status is PlayerStatus.Stopped or PlayerStatus.Idle or PlayerStatus.Error or PlayerStatus.Ended)
                    MaybeRecover(_state, elapsed);
                else CorrectDrift(_state, elapsed);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _t.MessageReceived -= OnMessage;
        _t.MembersChanged -= OnMembersChanged;
        _t.Notice -= OnNotice;
        _p.Ended -= OnPlayerEnded;
    }
}
