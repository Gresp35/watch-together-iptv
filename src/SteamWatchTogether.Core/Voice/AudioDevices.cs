using System.Text;
using Silk.NET.OpenAL;
using Silk.NET.OpenAL.Extensions.EXT;

namespace SteamWatchTogether.Voice;

/// <summary>OpenAL Soft üzerinden mikrofon ve hoparlör listesi (Windows + macOS).</summary>
public static unsafe class AudioDevices
{
    private const int AllDevicesSpecifier = 0x1013;      // ALC_ALL_DEVICES_SPECIFIER
    private const int DefaultAllDevicesSpecifier = 0x1012;
    private const int CaptureDeviceSpecifier = 0x310;    // ALC_CAPTURE_DEVICE_SPECIFIER
    private const int DefaultCaptureSpecifier = 0x311;
    private const int DeviceSpecifier = 0x1005;

    private static readonly object Gate = new();
    private static ALContext? _alc;

    internal static ALContext Alc { get { lock (Gate) return _alc ??= ALContext.GetApi(true); } }

    private static byte* GetString(int param)
    {
        // alcGetString(NULL, param): Silk'in tür güvenli sarmalayıcıları ALL_DEVICES listesini vermediği için doğrudan çağır
        var fn = (delegate* unmanaged[Cdecl]<Device*, int, byte*>)Alc.GetProcAddress(null, "alcGetString");
        if (fn == null) return null;
        return fn(null, param);
    }

    private static List<string> ParseList(byte* p)
    {
        var list = new List<string>();
        if (p == null) return list;
        while (*p != 0)
        {
            int len = 0;
            while (p[len] != 0) len++;
            list.Add(Encoding.UTF8.GetString(p, len));
            p += len + 1;
        }
        return list;
    }

    private static string? ParseOne(byte* p)
    {
        if (p == null || *p == 0) return null;
        int len = 0; while (p[len] != 0) len++;
        return Encoding.UTF8.GetString(p, len);
    }

    public static IReadOnlyList<string> Microphones()
    {
        try { lock (Gate) return ParseList(GetString(CaptureDeviceSpecifier)).Distinct().ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public static IReadOnlyList<string> Speakers()
    {
        try
        {
            lock (Gate)
            {
                var all = ParseList(GetString(AllDevicesSpecifier));
                if (all.Count == 0) all = ParseList(GetString(DeviceSpecifier));
                return all.Distinct().ToList();
            }
        }
        catch { return Array.Empty<string>(); }
    }

    public static string? DefaultMicrophone() { try { lock (Gate) return ParseOne(GetString(DefaultCaptureSpecifier)); } catch { return null; } }
    public static string? DefaultSpeaker() { try { lock (Gate) return ParseOne(GetString(DefaultAllDevicesSpecifier)); } catch { return null; } }

    /// <summary>Ekranda gösterilecek ad ("OpenAL Soft on Mikrofon (…)" → "Mikrofon (…)").</summary>
    public static string Pretty(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "Sistem varsayılanı";
        const string pfx = "OpenAL Soft on ";
        return name.StartsWith(pfx, StringComparison.Ordinal) ? name[pfx.Length..] : name;
    }
}

/// <summary>
/// OpenAL Soft mikrofon yakalama: 48 kHz mono 16 bit. <see cref="Read"/> ile birikmiş örnekler alınır.
/// </summary>
public sealed unsafe class MicCapture : IDisposable
{
    public const int SampleRate = 48000;
    private readonly Capture _cap;
    private readonly Device* _dev;
    private bool _disposed;
    public string? DeviceName { get; }

    public MicCapture(string? deviceName)
    {
        var alc = AudioDevices.Alc;
        if (!alc.TryGetExtension<Capture>(null, out var cap)) throw new InvalidOperationException("Ses kaydı desteklenmiyor (OpenAL capture yok).");
        _cap = cap;
        // 0.5 sn halka tampon: arayüz kısa süre takılsa da örnek kaybolmaz
        _dev = _cap.CaptureOpenDevice(string.IsNullOrEmpty(deviceName) ? null : deviceName, SampleRate, BufferFormat.Mono16, SampleRate / 2);
        if (_dev == null && !string.IsNullOrEmpty(deviceName))
        {
            _dev = _cap.CaptureOpenDevice(null, SampleRate, BufferFormat.Mono16, SampleRate / 2); // seçili cihaz yoksa varsayılan
            deviceName = null;
        }
        if (_dev == null) throw new InvalidOperationException("Mikrofon açılamadı. Mikrofon bağlı mı ve izin verildi mi?");
        DeviceName = deviceName;
        _cap.CaptureStart(_dev);
    }

    /// <summary>Hazır örnekleri <paramref name="dest"/> içine yazar; yazılan örnek sayısını döner.</summary>
    public int Read(short[] dest)
    {
        if (_disposed) return 0;
        int avail = _cap.GetAvailableSamples(_dev);
        int n = Math.Min(avail, dest.Length);
        if (n <= 0) return 0;
        fixed (short* p = dest) _cap.CaptureSamples(_dev, p, n);
        return n;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cap.CaptureStop(_dev); _cap.CaptureCloseDevice(_dev); } catch { }
    }

    /// <summary>Kök ortalama kare seviyesi (0..1).</summary>
    public static float Rms(ReadOnlySpan<short> s)
    {
        if (s.Length == 0) return 0;
        double sum = 0;
        foreach (var v in s) sum += (double)v * v;
        return (float)(Math.Sqrt(sum / s.Length) / 32768.0);
    }
}
