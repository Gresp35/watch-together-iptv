using System.Diagnostics;
using FlashCap;
using LibVLCSharp.Shared;
using SkiaSharp;
using SteamWatchTogether.Playback;

namespace SteamWatchTogether.Video;

/// <summary>Bir kamera. Key: arka uç + kimlik (ayar dosyasında saklanır).</summary>
public sealed record CameraInfo(string Name, string Key);

/// <summary>Kamera listesi: Windows DirectShow / Media Foundation, macOS AVFoundation (FlashCap).</summary>
public static class Cameras
{
    public const string VlcDefaultKey = "vlc|default";

    public static IReadOnlyList<CameraInfo> List()
    {
        var list = new List<CameraInfo>();
        try
        {
            var all = new CaptureDevices().EnumerateDescriptors().Where(d => d.Characteristics.Length > 0).ToList();
            IEnumerable<CaptureDeviceDescriptor> pick;
            if (OperatingSystem.IsWindows())
            {
                var ds = all.Where(d => d.DeviceType == DeviceTypes.DirectShow).ToList();
                pick = ds.Count > 0 ? ds : all.Where(d => d.DeviceType == DeviceTypes.MediaFoundation);
            }
            else pick = all;
            foreach (var d in pick)
                if (list.All(c => c.Name != d.Name)) list.Add(new CameraInfo(d.Name, KeyOf(d)));
        }
        catch { }
        if (OperatingSystem.IsMacOS() && list.Count == 0) list.Add(new CameraInfo("Varsayılan kamera", VlcDefaultKey));
        return list;
    }

    internal static string KeyOf(CaptureDeviceDescriptor d) => $"{d.DeviceType}|{d.Identity}";

    internal static CaptureDeviceDescriptor? Find(string? key)
    {
        var all = new CaptureDevices().EnumerateDescriptors().Where(d => d.Characteristics.Length > 0).ToList();
        if (!string.IsNullOrEmpty(key))
        {
            var exact = all.FirstOrDefault(d => KeyOf(d) == key);
            if (exact != null) return exact;
        }
        var names = List();
        var first = names.FirstOrDefault(n => n.Key != VlcDefaultKey);
        return first == null ? null : all.FirstOrDefault(d => KeyOf(d) == first.Key);
    }

    /// <summary>~640x480, ≥15 fps, mümkünse kameranın kendi JPEG'i (en az işlemci).</summary>
    internal static VideoCharacteristics? Choose(VideoCharacteristics[] chars) => Choose(chars, OperatingSystem.IsMacOS());

    /// <param name="mac">
    /// macOS'te FlashCap 1.14 YUYV/UYVY eşlemesini ters yapıyor (mavi görüntü) ve satır dolgusunu yok sayıyor (bozuk görüntü).
    /// Bu yüzden orada yalnızca 32BGRA (ARGB32) seçilir; kare <see cref="CameraCapture.DecodeRawBgra"/> ile elle çözülür.
    /// </param>
    internal static VideoCharacteristics? Choose(VideoCharacteristics[] chars, bool mac)
    {
        var ok = chars.Where(c => (mac ? c.PixelFormat == PixelFormats.ARGB32
                                       : c.PixelFormat is PixelFormats.JPEG or PixelFormats.YUYV or PixelFormats.UYVY or PixelFormats.NV12
                                           or PixelFormats.RGB24 or PixelFormats.RGB32 or PixelFormats.ARGB32)
                                  && c.Width >= 160 && c.Height >= 120).ToList();
        if (ok.Count == 0) return null;
        double Cost(VideoCharacteristics c)
        {
            double fps = c.FramesPerSecond.Denominator == 0 ? 30 : (double)c.FramesPerSecond.Numerator / c.FramesPerSecond.Denominator;
            double cost = Math.Abs(c.Width * c.Height - 640 * 480) / 1000.0;
            if (fps < 14) cost += 5000;
            if (fps > 31) cost += 50;
            if (c.PixelFormat != PixelFormats.JPEG) cost += 20;
            return cost;
        }
        return ok.OrderBy(Cost).First();
    }
}

/// <summary>
/// Kameradan kare alır, küçültüp JPEG'e çevirir (<see cref="Frame"/>). Saniyede en fazla <c>fps</c> kare üretir.
/// macOS'te FlashCap görüntü vermezse VLC'nin AVFoundation girişine (avcapture://) düşer.
/// </summary>
public sealed class CameraCapture : IDisposable
{
    private readonly int _maxW, _maxH, _intervalMs;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastFrameMs = -100000;
    private CaptureDevice? _fc;
    private VlcCamera? _vlc;
    private volatile bool _disposed;
    private readonly TaskCompletionSource _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _encoding;

    public string Name { get; private set; } = "";
    public long Frames;
    public int Quality { get; set; } = 62;
    /// <summary>Yeni JPEG kare (kamera iş parçacığından).</summary>
    public event Action<byte[]>? Frame;

    private CameraCapture(int fps, int maxW, int maxH) { _intervalMs = 1000 / Math.Clamp(fps, 1, 30); _maxW = maxW; _maxH = maxH; }

    public static async Task<CameraCapture> StartAsync(string? key, int fps = 10, int maxW = 384, int maxH = 288)
    {
        var cam = new CameraCapture(fps, maxW, maxH);
        try
        {
            if (key == Cameras.VlcDefaultKey && OperatingSystem.IsMacOS()) { cam.StartVlc(null); }
            else
            {
                var d = Cameras.Find(key);
                if (d == null)
                {
                    if (OperatingSystem.IsMacOS()) cam.StartVlc(null);
                    else throw new InvalidOperationException("Kamera bulunamadı.");
                }
                else
                {
                    try { await cam.StartFlashCapAsync(d).ConfigureAwait(false); }
                    catch when (OperatingSystem.IsMacOS()) { cam.StopFlashCap(); cam.StartVlc(d.Identity?.ToString()); }
                    if (OperatingSystem.IsMacOS() && !await cam.WaitFirstFrameAsync(5000).ConfigureAwait(false))
                    {
                        cam.StopFlashCap();
                        cam.StartVlc(d.Identity?.ToString());
                    }
                }
            }
            if (!await cam.WaitFirstFrameAsync(8000).ConfigureAwait(false))
                throw new InvalidOperationException("Kamera görüntü vermiyor. Başka bir uygulama kamerayı kullanıyor olabilir" +
                                                    (OperatingSystem.IsMacOS() ? " ya da kamera izni verilmemiş (Sistem Ayarları → Gizlilik ve Güvenlik → Kamera)." : "."));
            return cam;
        }
        catch
        {
            cam.Dispose();
            throw;
        }
    }

    private async Task<bool> WaitFirstFrameAsync(int ms)
    {
        if (Interlocked.Read(ref Frames) > 0) return true;
        var done = await Task.WhenAny(_firstFrame.Task, Task.Delay(ms)).ConfigureAwait(false);
        return done == _firstFrame.Task;
    }

    private async Task StartFlashCapAsync(CaptureDeviceDescriptor d)
    {
        var ch = Cameras.Choose(d.Characteristics) ?? throw new InvalidOperationException("Kameranın desteklenen bir görüntü biçimi yok.");
        Name = d.Name;
        if (OperatingSystem.IsMacOS())
        {
            int w = ch.Width, h = ch.Height;
            _fc = await d.OpenAsync(ch, TranscodeFormats.DoNotTranscode, false, 1, scope => OnMacFrame(scope, w, h)).ConfigureAwait(false);
        }
        else _fc = await d.OpenAsync(ch, TranscodeFormats.Auto, false, 1, OnFlashCapFrame).ConfigureAwait(false);
        await _fc.StartAsync().ConfigureAwait(false);
    }

    private void StopFlashCap()
    {
        var fc = _fc; _fc = null;
        if (fc == null) return;
        try { fc.StopAsync().Wait(2000); } catch { }
        try { fc.Dispose(); } catch { }
    }

    private void StartVlc(string? uniqueId)
    {
        _vlc = new VlcCamera(uniqueId, _maxW, _maxH, OnBgraFrame);
        if (string.IsNullOrEmpty(Name)) Name = "Kamera";
    }

    private bool Due()
    {
        long now = _clock.ElapsedMilliseconds;
        if (now - Interlocked.Read(ref _lastFrameMs) < _intervalMs) return false;
        if (Interlocked.CompareExchange(ref _encoding, 1, 0) != 0) return false;
        Interlocked.Exchange(ref _lastFrameMs, now);
        return true;
    }

    private void OnFlashCapFrame(PixelBufferScope scope)
    {
        if (_disposed || !Due()) return;
        try
        {
            var img = scope.Buffer.ExtractImage(); // BMP ya da JPEG
            scope.ReleaseNow();
            using var bmp = SKBitmap.Decode(img);
            if (bmp != null) Emit(bmp);
        }
        catch { }
        finally { Interlocked.Exchange(ref _encoding, 0); }
    }

    private void OnMacFrame(PixelBufferScope scope, int w, int h)
    {
        if (_disposed || !Due()) return;
        try
        {
            var seg = scope.Buffer.ReferImage();
            using var bmp = DecodeRawBgra(seg.AsSpan(), w, h);
            scope.ReleaseNow();
            if (bmp != null) Emit(bmp);
        }
        catch { }
        finally { Interlocked.Exchange(ref _encoding, 0); }
    }

    /// <summary>
    /// FlashCap'in macOS ham karesi: BMP başlığı + CVPixelBuffer içeriği (yukarıdan aşağı 32BGRA, satır sonlarında dolgu olabilir).
    /// Satır genişliği veri boyutundan çıkarılır.
    /// </summary>
    public static SKBitmap? DecodeRawBgra(ReadOnlySpan<byte> container, int w, int h)
    {
        if (w <= 0 || h <= 0 || container.Length < 54 || container[0] != 0x42 || container[1] != 0x4d) return null;
        int off = BitConverter.ToInt32(container.Slice(10, 4));
        if (off < 54 || off >= container.Length) return null;
        var data = container[off..];
        int stride = data.Length / h;
        if (stride < w * 4) return null;
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        unsafe
        {
            byte* dst = (byte*)bmp.GetPixels();
            int rb = bmp.RowBytes;
            fixed (byte* src = data)
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(src + (long)y * stride, dst + (long)y * rb, rb, w * 4);
            // Alfa kanalı kameradan 0 gelebilir; opak yap
            for (int y = 0; y < h; y++)
            {
                byte* row = dst + (long)y * rb;
                for (int x = 0; x < w; x++) row[x * 4 + 3] = 255;
            }
        }
        return bmp;
    }

    private void OnBgraFrame(VideoFrameSink sink)
    {
        if (_disposed || !Due()) return;
        try
        {
            int w = sink.Width, h = sink.Height;
            if (w <= 0 || h <= 0) return;
            using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            if (sink.CopyTo(bmp.GetPixels(), bmp.RowBytes, w, h)) Emit(bmp);
        }
        catch { }
        finally { Interlocked.Exchange(ref _encoding, 0); }
    }

    private void Emit(SKBitmap src)
    {
        var jpeg = Encode(src, _maxW, _maxH, Quality);
        if (jpeg == null) return;
        Interlocked.Increment(ref Frames);
        _firstFrame.TrySetResult();
        Frame?.Invoke(jpeg);
    }

    /// <summary>Kareyi sığdırıp JPEG'e çevirir (test edilebilir).</summary>
    public static byte[]? Encode(SKBitmap src, int maxW, int maxH, int quality)
    {
        double scale = Math.Min(1.0, Math.Min((double)maxW / src.Width, (double)maxH / src.Height));
        int w = Math.Max(2, (int)Math.Round(src.Width * scale)), h = Math.Max(2, (int)Math.Round(src.Height * scale));
        SKBitmap? scaled = null;
        try
        {
            var use = src;
            if (w != src.Width || h != src.Height)
            {
                scaled = src.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque), SKFilterQuality.Medium);
                if (scaled == null) return null;
                use = scaled;
            }
            using var image = SKImage.FromBitmap(use);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            return data?.ToArray();
        }
        finally { scaled?.Dispose(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopFlashCap();
        _vlc?.Dispose();
        _vlc = null;
    }

    /// <summary>macOS yedeği: VLC avcapture:// girişi, kareler <see cref="VideoFrameSink"/> ile BGRA belleğe.</summary>
    private sealed class VlcCamera : IDisposable
    {
        private readonly LibVLC _lib;
        private readonly MediaPlayer _mp;
        private readonly VideoFrameSink _sink;
        private readonly Media _media;

        public VlcCamera(string? uniqueId, int maxW, int maxH, Action<VideoFrameSink> onFrame)
        {
            VlcPlayerController.EnsureCore();
            _lib = new LibVLC(false, "--no-audio", "--no-video-title-show", "--no-stats", "--no-osd");
            _mp = new MediaPlayer(_lib) { EnableHardwareDecoding = false };
            _sink = new VideoFrameSink { MaxWidth = maxW, MaxHeight = maxH };
            _sink.FrameReady += () => onFrame(_sink);
            _sink.Attach(_mp);
            _media = new Media(_lib, "avcapture://" + (uniqueId ?? ""), FromType.FromLocation);
            _media.AddOption(":no-audio");
            _media.AddOption(":live-caching=150");
            _mp.Play(_media);
        }

        public void Dispose()
        {
            try { _mp.Stop(); } catch { }
            _mp.Dispose(); _media.Dispose(); _lib.Dispose(); _sink.Dispose();
        }
    }
}
