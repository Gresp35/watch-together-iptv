using System.Diagnostics;
using System.Collections.Concurrent;
using LibVLCSharp.Shared;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.Playback;

/// <summary>
/// LibVLC tabanlı oynatıcı. Tüm LibVLC çağrıları tek bir iş parçacığında sıraya alınır; böylece UI donmaz ve
/// LibVLC olay geri çağrılarının içinden LibVLC çağırma (kilitlenme) riski olmaz.
/// </summary>
public sealed class VlcPlayerController : IPlayerController, IDisposable
{
    private static bool _coreInit;
    private static readonly object CoreGate = new();

    public LibVLC LibVlc { get; }
    public MediaPlayer Player { get; }

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _worker;
    private volatile PlayerStatus _status = PlayerStatus.Idle;
    private volatile string? _url;
    private long _pendingStartMs;
    private volatile bool _pendingPaused;
    private volatile bool _disposed;
    private Media? _currentMedia;

    public string? CurrentUrl => _url;
    public PlayerStatus Status => _status;
    public string? LastError { get; private set; }

    public long PositionMs
    {
        get
        {
            if (_disposed) return 0;
            if (_status is PlayerStatus.Opening) return Interlocked.Read(ref _pendingStartMs);
            try { var t = Player.Time; return t < 0 ? 0 : t; } catch { return 0; }
        }
    }

    public long LengthMs { get { if (_disposed) return 0; try { var l = Player.Length; return l < 0 ? 0 : l; } catch { return 0; } } }
    public bool IsDisposed => _disposed;
    public bool IsSeekable => _status is PlayerStatus.Playing or PlayerStatus.Paused && _url != null;

    public event Action? Ended;
    public event Action<string>? Error;
    public event Action<PlayerStatus>? StatusChanged;

    public static void EnsureCore()
    {
        lock (CoreGate)
        {
            if (_coreInit) return;
            if (OperatingSystem.IsMacOS())
            {
                var dir = FindMacLibVlcDir();
                if (dir != null)
                {
                    var plugins = Path.Combine(dir, "vlc", "plugins");
                    if (!Directory.Exists(plugins)) plugins = Path.Combine(dir, "plugins");
                    if (Directory.Exists(plugins)) Environment.SetEnvironmentVariable("VLC_PLUGIN_PATH", plugins);
                    Core.Initialize(dir);
                }
                else Core.Initialize(); // sistemde kurulu VLC.app'e düşer
            }
            else Core.Initialize();
            _coreInit = true;
        }
    }

    /// <summary>macOS: paket içindeki libvlc.dylib klasörünü bulur (libvlc/osx-arm64/lib, libvlc/osx-x64/lib, ...).</summary>
    public static string? FindMacLibVlcDir()
    {
        var bas = AppContext.BaseDirectory;
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        string[] candidates =
        {
            Path.Combine(bas, "libvlc", arch, "lib"),
            Path.Combine(bas, "libvlc", "osx-x64", "lib"),
            Path.Combine(bas, "libvlc", "osx-arm64", "lib"),
            Path.Combine(bas, "lib"),
            Path.Combine(bas, "..", "Frameworks", "lib"),
            "/Applications/VLC.app/Contents/MacOS/lib",
        };
        return candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "libvlc.dylib")));
    }

    public VideoFrameSink? Sink { get; }

    public VlcPlayerController(bool headless = false, VideoFrameSink? sink = null)
    {
        EnsureCore();
        var args = new List<string> { "--no-video-title-show", "--no-snapshot-preview", "--no-stats", "--no-osd" };
        if (headless) { args.Add("--vout=dummy"); args.Add("--aout=dummy"); }
        LibVlc = new LibVLC(enableDebugLogs: false, args.ToArray());
        // Donanım çözme kapalı: kareler zaten belleğe (VideoFrameSink) kopyalanıyor ve VLC 3, GPU'da çözülen karelere
        // bu çıktıda altyazı bindirmiyor (altyazı seçilir ama ekranda görünmez). Yazılım çözmede altyazılar çizilir.
        Player = new MediaPlayer(LibVlc) { EnableHardwareDecoding = false, EnableKeyInput = false, EnableMouseInput = false };
        if (sink != null && !headless) { Sink = sink; sink.Attach(Player); }

        Player.Opening += (_, _) => SetStatus(PlayerStatus.Opening);
        Player.Buffering += (_, e) => { if (_status == PlayerStatus.Opening && e.Cache < 100) SetStatus(PlayerStatus.Buffering); };
        Player.Playing += (_, _) =>
        {
            if (_safeStopping) return;
            SetStatus(PlayerStatus.Playing);
            long start = Interlocked.Read(ref _pendingStartMs);
            if (_pendingPaused) Enqueue(() =>
            {
                if (!_pendingPaused) return;
                Player.SetPause(true);
                // Duraklatılmış açılışta start-time bazen ilk kare çözülmeden uygulanmaz: konumu açıkça ayarla
                if (start > 0 && Player.IsSeekable && Math.Abs(Player.Time - start) > 1000) Player.Time = start;
            });
        };
        Player.Paused += (_, _) => { if (!_resolving) SetStatus(PlayerStatus.Paused); };
        Player.Stopped += (_, _) => { if (!_resolving && _status != PlayerStatus.Ended && _status != PlayerStatus.Error) SetStatus(PlayerStatus.Stopped); };
        Player.EndReached += (_, _) =>
        {
            SetStatus(PlayerStatus.Ended);
            ThreadPool.QueueUserWorkItem(_ => Ended?.Invoke());
        };
        Player.EncounteredError += (_, _) =>
        {
            LastError = "Yayın açılamadı veya bağlantı koptu.";
            SetStatus(PlayerStatus.Error);
            ThreadPool.QueueUserWorkItem(_ => Error?.Invoke(LastError));
        };

        _worker = new Thread(WorkLoop) { IsBackground = true, Name = "VLC-Commands" };
        _worker.Start();
    }

    private void SetStatus(PlayerStatus s)
    {
        if (_status == s) return;
        _status = s;
        var h = StatusChanged;
        if (h != null) ThreadPool.QueueUserWorkItem(_ => h(s));
    }

    private void Enqueue(Action a) { if (!_disposed) _queue.Add(a); }

    private void WorkLoop()
    {
        foreach (var a in _queue.GetConsumingEnumerable())
        {
            try { a(); } catch (Exception ex) { LastError = ex.Message; }
        }
    }

    public void Load(MediaRef media, long startMs, bool paused)
    {
        _url = media.Url;
        Interlocked.Exchange(ref _pendingStartMs, Math.Max(0, startMs));
        _pendingPaused = paused;
        _status = PlayerStatus.Opening;
        var opts = media.Options?.ToList() ?? new List<string>();
        int token = Interlocked.Increment(ref _loadToken);
        AudioLabels = Array.Empty<string>();
        SubtitleLabels = Array.Empty<string>();
        _userPickedSpu = false;

        if (YouTube.IsYouTubeUrl(media.Url))
        {
            // Akış adresleri kişiye/IP'ye özel: her oynatıcı bağlantıyı kendisi çözer, sonra açar.
            _resolving = true;
            Enqueue(SafeStop);
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = await YouTube.ResolveAsync(media.Url).ConfigureAwait(false);
                    if (token != Volatile.Read(ref _loadToken) || _disposed) return;
                    var yopts = new List<string>(opts) { ":network-caching=1500" };
                    // Ses dilleri ayrı girişler olarak eklenir; VLC ilkini (orijinal dil) seçer, diğerleri menüden seçilir
                    var audioUrls = s.Audios.Count > 0 ? s.Audios.Select(a => a.Url).ToList() : (s.AudioUrl != null ? new List<string> { s.AudioUrl } : new List<string>());
                    if (audioUrls.Count > 0) yopts.Add(":input-slave=" + string.Join("#", audioUrls));
                    AudioLabels = s.Audios.Count > 1 ? s.Audios.Select(a => a.Label).ToArray() : Array.Empty<string>();
                    Enqueue(() => { if (token == Volatile.Read(ref _loadToken)) Open(s.VideoUrl, media.IsLive || s.IsLive, Interlocked.Read(ref _pendingStartMs), yopts, isYouTube: true); });
                    if (!s.IsLive) _ = AddYouTubeCaptionsAsync(media.Url, s.Audios.FirstOrDefault()?.Language, token);
                }
                catch (Exception ex)
                {
                    if (token != Volatile.Read(ref _loadToken) || _disposed) return;
                    _resolving = false;
                    LastError = ex.Message;
                    SetStatus(PlayerStatus.Error);
                    Error?.Invoke(LastError);
                }
            });
            return;
        }

        _resolving = false;
        Enqueue(() => Open(media.Url, media.IsLive, startMs, opts, isYouTube: false));
    }

    private int _loadToken;
    private volatile bool _resolving;

    /// <summary>YouTube ses dillerinin adları (VLC ses parçası sırasıyla; boşsa VLC'nin adları kullanılır).</summary>
    public IReadOnlyList<string> AudioLabels { get; private set; } = Array.Empty<string>();
    /// <summary>YouTube altyazılarının adları (eklenen altyazı parçası sırasıyla).</summary>
    public IReadOnlyList<string> SubtitleLabels { get; private set; } = Array.Empty<string>();
    /// <summary>YouTube altyazıları eklendiğinde.</summary>
    public event Action? TracksChanged;

    private async Task AddYouTubeCaptionsAsync(string url, string? originalLanguage, int token)
    {
        var caps = await YouTube.GetCaptionsAsync(url, originalLanguage).ConfigureAwait(false);
        if (caps.Count == 0 || token != Volatile.Read(ref _loadToken) || _disposed) return;
        // Altyazı ancak akış açıldıktan sonra eklenebilir
        var sw = Stopwatch.StartNew();
        while (_status != PlayerStatus.Playing && _status != PlayerStatus.Paused && sw.ElapsedMilliseconds < 30000)
        {
            if (token != Volatile.Read(ref _loadToken) || _disposed) return;
            await Task.Delay(200).ConfigureAwait(false);
        }
        Enqueue(() =>
        {
            if (token != Volatile.Read(ref _loadToken)) return;
            var added = new List<string>();
            foreach (var c in caps)
                if (Player.AddSlave(MediaSlaveType.Subtitle, new Uri(c.FilePath).AbsoluteUri, false)) added.Add(c.Label);
            SubtitleLabels = added;
            // VLC eklenen altyazıyı açabiliyor: varsayılan olarak kapalı başlasın
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(800);
                Enqueue(() => { if (token == Volatile.Read(ref _loadToken) && !_userPickedSpu) Player.SetSpu(-1); });
                TracksChanged?.Invoke();
            });
        });
    }

    private volatile bool _userPickedSpu;
    /// <summary>Kullanıcı altyazı seçti (YouTube altyazıları eklenince seçimi bozulmasın).</summary>
    public void MarkSubtitlePicked() => _userPickedSpu = true;

    private void Open(string url, bool live, long startMs, List<string> opts, bool isYouTube)
    {
        Media m = File.Exists(url)
            ? new Media(LibVlc, url, FromType.FromPath)
            : new Media(LibVlc, url, FromType.FromLocation);
        if (!isYouTube) m.AddOption(":network-caching=" + (live ? 2000 : 3000));
        m.AddOption(":http-reconnect");
        if (startMs > 0 && !live) m.AddOption(":start-time=" + (startMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var o in opts) if (o.StartsWith(':')) m.AddOption(o);
        _resolving = false;
        if (Player.State == VLCState.Paused) SafeStop(); // bkz. SafeStop
        Player.Play(m);
        var old = _currentMedia;
        _currentMedia = m;
        old?.Dispose();
    }

    public void Play()
    {
        _pendingPaused = false;
        Enqueue(() =>
        {
            if (_resolving) return; // YouTube çözülüyor: açılınca _pendingPaused=false ile oynar
            if (Player.State == VLCState.Paused) Player.SetPause(false);
            else if (Player.State is VLCState.Stopped or VLCState.Ended or VLCState.NothingSpecial && _currentMedia != null) Player.Play();
        });
    }

    public void Pause()
    {
        _pendingPaused = true;
        Enqueue(() => { if (Player.State is VLCState.Playing or VLCState.Buffering or VLCState.Opening) Player.SetPause(true); });
    }

    public void Stop()
    {
        Interlocked.Increment(ref _loadToken);
        _resolving = false;
        _url = null;
        _pendingPaused = false;
        _status = PlayerStatus.Stopped;
        Enqueue(SafeStop);
    }

    /// <summary>
    /// libVLC 3.0.x, ağ akışı (ör. YouTube) DURAKLATILMIŞKEN durdurulunca prefetch süzgecinde çöküyor.
    /// Önce sessizce devam ettir, akış gerçekten oynamaya başlayınca durdur.
    /// </summary>
    private void SafeStop()
    {
        if (Player.State == VLCState.Paused)
        {
            bool mute = Player.Mute;
            _safeStopping = true;
            try
            {
                Player.Mute = true;
                Player.SetPause(false);
                // Devam komutu eşzamansız: akış okuyucusu (prefetch) gerçekten uyanana kadar bekle
                // Konum gerçekten ilerleyene (okuma iş parçacıkları uyanana) kadar bekle
                long t0 = Player.Time;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while ((Player.State == VLCState.Paused || Player.Time == t0) && sw.ElapsedMilliseconds < 2000) Thread.Sleep(20);
                Thread.Sleep(150);
                Player.Stop();
            }
            finally { _safeStopping = false; Player.Mute = mute; }
        }
        else Player.Stop();
    }

    private volatile bool _safeStopping;

    public void Seek(long ms)
    {
        ms = Math.Max(0, ms);
        if (_status is PlayerStatus.Opening or PlayerStatus.Buffering) Interlocked.Exchange(ref _pendingStartMs, ms);
        Enqueue(() => { if (Player.IsSeekable) Player.Time = ms; });
    }

    public int Volume { get => _disposed ? 0 : Player.Volume; set { if (!_disposed) Player.Volume = Math.Clamp(value, 0, 150); } }
    public bool Mute { get => !_disposed && Player.Mute; set { if (!_disposed) Player.Mute = value; } }

    /// <summary>Kuyruktaki tüm komutlar işlenene kadar bekler (testler için).</summary>
    public bool Flush(int timeoutMs = 5000)
    {
        using var done = new ManualResetEventSlim();
        Enqueue(() => done.Set());
        return done.Wait(timeoutMs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        _worker.Join(3000);
        try { SafeStop(); } catch { }
        // Olay işleyicileri ThreadPool'da çalışıyor olabilir; native nesneleri bıraktıktan sonra onlara erişilmez (_disposed korumaları)
        Player.Dispose();
        _currentMedia?.Dispose();
        LibVlc.Dispose();
    }
}
