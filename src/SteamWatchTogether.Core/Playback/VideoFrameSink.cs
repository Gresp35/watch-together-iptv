using System.Runtime.InteropServices;
using LibVLCSharp.Shared;

namespace SteamWatchTogether.Playback;

/// <summary>
/// LibVLC'nin video karelerini BGRA belleğe çizdirir (platformdan bağımsız; UI kareyi kendi yüzeyine kopyalar).
/// Böylece kontroller videonun üzerine bindirilebilir (Windows ve macOS'te aynı davranış).
/// </summary>
public sealed class VideoFrameSink : IDisposable
{
    private readonly object _gate = new();
    private IntPtr _buffer;
    private int _bufSize;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Pitch => Width * 4;
    private long _frameNo;
    public long FrameNumber => Interlocked.Read(ref _frameNo);
    /// <summary>Yeni kare hazır olduğunda (VLC iş parçacığından) çağrılır.</summary>
    public event Action? FrameReady;

    // Delegeleri GC'den korumak için alan olarak tut
    private readonly MediaPlayer.LibVLCVideoFormatCb _format;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanup;
    private readonly MediaPlayer.LibVLCVideoLockCb _lock;
    private readonly MediaPlayer.LibVLCVideoUnlockCb _unlock;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _display;

    /// <summary>Çözünürlük üst sınırı (CPU kopyası maliyetini sınırlar).</summary>
    public int MaxWidth { get; set; } = 1920;
    public int MaxHeight { get; set; } = 1080;

    public VideoFrameSink()
    {
        _format = Format; _cleanup = Cleanup; _lock = Lock; _unlock = Unlock; _display = Display;
    }

    public void Attach(MediaPlayer player)
    {
        player.SetVideoFormatCallbacks(_format, _cleanup);
        player.SetVideoCallbacks(_lock, _unlock, _display);
    }

    private uint Format(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        // RV32 = BGRA (little-endian)
        var fourcc = new byte[] { (byte)'R', (byte)'V', (byte)'3', (byte)'2' };
        Marshal.Copy(fourcc, 0, chroma, 4);
        uint w = width, h = height;
        if (w == 0 || h == 0) { w = 1280; h = 720; }
        double scale = Math.Min(1.0, Math.Min((double)MaxWidth / w, (double)MaxHeight / h));
        w = (uint)Math.Max(2, Math.Round(w * scale)) & ~1u;
        h = (uint)Math.Max(2, Math.Round(h * scale)) & ~1u;
        width = w; height = h;
        pitches = w * 4;
        lines = h;
        lock (_gate)
        {
            int size = (int)(w * h * 4);
            if (size != _bufSize)
            {
                if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
                _buffer = Marshal.AllocHGlobal(size);
                _bufSize = size;
            }
            Width = (int)w; Height = (int)h;
        }
        return 1;
    }

    private void Cleanup(ref IntPtr opaque) { }

    private IntPtr Lock(IntPtr opaque, IntPtr planes)
    {
        Monitor.Enter(_gate);
        Marshal.WriteIntPtr(planes, _buffer);
        return IntPtr.Zero;
    }

    private void Unlock(IntPtr opaque, IntPtr picture, IntPtr planes) => Monitor.Exit(_gate);

    private void Display(IntPtr opaque, IntPtr picture)
    {
        Interlocked.Increment(ref _frameNo);
        FrameReady?.Invoke();
    }

    /// <summary>Son kareyi hedef belleğe kopyalar. Hedef boyutu farklıysa false döner.</summary>
    public unsafe bool CopyTo(IntPtr dest, int destPitch, int width, int height)
    {
        lock (_gate)
        {
            if (_buffer == IntPtr.Zero || width != Width || height != Height) return false;
            int rowBytes = Width * 4;
            byte* src = (byte*)_buffer;
            byte* dst = (byte*)dest;
            for (int y = 0; y < Height; y++)
                Buffer.MemoryCopy(src + y * rowBytes, dst + y * destPitch, destPitch, rowBytes);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero; _bufSize = 0;
        }
    }
}
