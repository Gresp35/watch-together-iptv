using Silk.NET.OpenAL;

namespace SteamWatchTogether.Voice;

/// <summary>OpenAL Soft ile akışlı PCM16 mono çıkış; her konuşmacıya ayrı kaynak (karıştırmayı OpenAL yapar).</summary>
public sealed unsafe class OpenAlOutput : IDisposable
{
    private readonly ALContext _alc;
    private readonly AL _al;
    private readonly Device* _device;
    private readonly Context* _context;
    private readonly Dictionary<string, uint> _sources = new();
    private readonly Dictionary<uint, DateTime> _waitingSince = new();
    /// <summary>Oynatmaya başlamadan önce biriktirilecek tampon (titreşim payı).</summary>
    private const int StartBuffers = 3;
    public string? DeviceName { get; }
    private bool _disposed;
    /// <summary>Kaynak başına kuyruktaki tampon üst sınırı (~gecikme sınırı).</summary>
    private const int MaxQueued = 16;

    public OpenAlOutput(string? deviceName = null)
    {
        _alc = ALContext.GetApi(true);
        _al = AL.GetApi(true);
        _device = string.IsNullOrEmpty(deviceName) ? null : _alc.OpenDevice(deviceName);
        if (_device == null) { _device = _alc.OpenDevice(null); deviceName = null; } // seçili cihaz yoksa varsayılan
        if (_device == null) throw new InvalidOperationException("Ses çıkış aygıtı açılamadı.");
        DeviceName = deviceName;
        _context = _alc.CreateContext(_device, null);
        _alc.MakeContextCurrent(_context);
        _al.SetListenerProperty(ListenerFloat.Gain, 1f);
    }

    public void SetGain(float g) { if (!_disposed) { _alc.MakeContextCurrent(_context); _al.SetListenerProperty(ListenerFloat.Gain, g); } }

    private uint SourceFor(string id)
    {
        if (_sources.TryGetValue(id, out var s)) return s;
        s = _al.GenSource();
        _al.SetSourceProperty(s, SourceBoolean.SourceRelative, true);
        _sources[id] = s;
        return s;
    }

    public void Queue(string speaker, byte[] pcm16, int length, int rate)
    {
        if (_disposed || length <= 1) return;
        _alc.MakeContextCurrent(_context);
        var src = SourceFor(speaker);
        UnqueueProcessed(src);
        _al.GetSourceProperty(src, GetSourceInteger.BuffersQueued, out int queued);
        if (queued >= MaxQueued) return; // çok gecikti: paketi at
        uint buf = _al.GenBuffer();
        fixed (byte* p = pcm16) _al.BufferData(buf, BufferFormat.Mono16, p, length & ~1, rate);
        _al.SourceQueueBuffers(src, 1, &buf);
        _al.GetSourceProperty(src, GetSourceInteger.SourceState, out int state);
        if (state != (int)SourceState.Playing)
        {
            // Konuşma başında birkaç paket biriktir: ağ titreşiminde kesik kesik duyulmasın
            if (queued + 1 >= StartBuffers) { _al.SourcePlay(src); _waitingSince.Remove(src); }
            else if (!_waitingSince.ContainsKey(src)) _waitingSince[src] = DateTime.UtcNow;
        }
    }

    private void UnqueueProcessed(uint src)
    {
        _al.GetSourceProperty(src, GetSourceInteger.BuffersProcessed, out int done);
        while (done-- > 0)
        {
            uint b;
            _al.SourceUnqueueBuffers(src, 1, &b);
            _al.DeleteBuffer(b);
        }
    }

    /// <summary>Çalınmış tamponları serbest bırakır.</summary>
    public void Recycle()
    {
        if (_disposed) return;
        _alc.MakeContextCurrent(_context);
        foreach (var s in _sources.Values) UnqueueProcessed(s);
        if (_waitingSince.Count == 0) return;
        foreach (var (src, since) in _waitingSince.ToList())
        {
            if ((DateTime.UtcNow - since).TotalMilliseconds < 80) continue;
            _al.GetSourceProperty(src, GetSourceInteger.BuffersQueued, out int q);
            if (q > 0) _al.SourcePlay(src);
            _waitingSince.Remove(src);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _alc.MakeContextCurrent(_context);
            foreach (var s in _sources.Values)
            {
                _al.SourceStop(s);
                UnqueueProcessed(s);
                _al.DeleteSource(s);
            }
            _alc.MakeContextCurrent(null);
            _alc.DestroyContext(_context);
            _alc.CloseDevice(_device);
        }
        catch { }
    }
}
