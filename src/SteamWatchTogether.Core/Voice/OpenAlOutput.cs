using Silk.NET.OpenAL;

namespace SteamWatchTogether.Voice;

/// <summary>OpenAL Soft ile akışlı PCM16 mono çıkış; her konuşmacıya ayrı kaynak (karıştırmayı OpenAL yapar).</summary>
public sealed unsafe class OpenAlOutput : IDisposable
{
    private readonly ALContext _alc;
    private readonly AL _al;
    private readonly Device* _device;
    private readonly Context* _context;
    private readonly Dictionary<ulong, uint> _sources = new();
    private bool _disposed;
    /// <summary>Kaynak başına kuyruktaki tampon üst sınırı (~gecikme sınırı).</summary>
    private const int MaxQueued = 24;

    public OpenAlOutput()
    {
        _alc = ALContext.GetApi(true);
        _al = AL.GetApi(true);
        _device = _alc.OpenDevice(null);
        if (_device == null) throw new InvalidOperationException("Ses çıkış aygıtı açılamadı.");
        _context = _alc.CreateContext(_device, null);
        _alc.MakeContextCurrent(_context);
        _al.SetListenerProperty(ListenerFloat.Gain, 1f);
    }

    public void SetGain(float g) { if (!_disposed) { _alc.MakeContextCurrent(_context); _al.SetListenerProperty(ListenerFloat.Gain, g); } }

    private uint SourceFor(ulong id)
    {
        if (_sources.TryGetValue(id, out var s)) return s;
        s = _al.GenSource();
        _al.SetSourceProperty(s, SourceBoolean.SourceRelative, true);
        _sources[id] = s;
        return s;
    }

    public void Queue(ulong speaker, byte[] pcm16, int length, int rate)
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
        if (state != (int)SourceState.Playing) _al.SourcePlay(src);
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
