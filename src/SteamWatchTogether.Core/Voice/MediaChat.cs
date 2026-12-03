using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.Voice;

/// <summary>
/// Odadaki sesli + görüntülü sohbet. Mikrofon OpenAL ile (seçilen cihazdan) yakalanır, Opus ile sıkıştırılıp
/// <see cref="IMediaChannel"/> (Steam P2P ya da LAN) üzerinden gönderilir; gelen ses her konuşmacı için ayrı OpenAL
/// kaynağında çalınır. Kamera kareleri JPEG olarak parçalanıp aynı kanaldan gider.
/// Tüm çağrılar tek iş parçacığından (arayüz zamanlayıcısı) yapılır; yalnızca <see cref="SendVideoFrame"/> her yerden çağrılabilir.
/// </summary>
public sealed class MediaChat : IDisposable
{
    public const byte TypeAudio = 1, TypeVideo = 2, TypeVideoOff = 3;
    public const int SampleRate = MicCapture.SampleRate;
    public const int FrameSamples = SampleRate / 50; // 20 ms
    public const int VideoChunk = 1150;

    private readonly IMediaChannel _ch;
    private OpenAlOutput? _out;
    private MicCapture? _mic;
    private readonly IOpusEncoder _enc;
    private readonly Dictionary<string, IOpusDecoder> _dec = new();
    private readonly Dictionary<string, DateTime> _lastHeard = new();
    private readonly Dictionary<string, DateTime> _lastVideo = new();
    private readonly short[] _pending = new short[SampleRate];
    private int _pendingCount;
    private readonly short[] _readBuf = new short[SampleRate / 2];
    private readonly short[] _decodeBuf = new short[5760];
    private readonly byte[] _pcmBytes = new byte[5760 * 2];
    private readonly byte[] _packet = new byte[1500];
    private ushort _audioSeq, _videoFrame;
    private bool _transmit, _voiceActivated;
    private DateTime _gateOpenUntil, _micIdleSince = DateTime.MaxValue;
    private bool _disposed;
    private float _volume = 1f;
    private byte[]? _pendingVideo;
    private bool _videoOffPending;
    private double _testPhase;

    public MediaChat(IMediaChannel channel, string? micDevice = null, string? outputDevice = null)
    {
        _ch = channel;
        MicDevice = micDevice;
        OpusCodecFactory.AttemptToUseNativeLibrary = false; // her platformda aynı (yönetilen) kodlayıcı
        _enc = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP, null);
        _enc.Bitrate = 32000;
        _enc.Complexity = 5;
        _enc.UseInbandFEC = true;
        _enc.PacketLossPercent = 5;
        SetOutputDevice(outputDevice);
    }

    // ── Ayarlar / durum ──
    public string? MicDevice { get; private set; }
    public string? OutputDevice => _out?.DeviceName;
    public string? OutputError { get; private set; }
    public string? MicError { get; private set; }
    public bool Deafened { get; set; }
    public float OutputVolume { get => _volume; set { _volume = Math.Clamp(value, 0f, 1f); _out?.SetGain(_volume); } }
    /// <summary>Açık mikrofonda konuşma eşiği (RMS 0..1).</summary>
    public float VoiceThreshold { get; set; } = 0.008f;
    public bool IsTransmitting => _transmit;
    /// <summary>Son 20 ms'lik mikrofon seviyesi (0..1).</summary>
    public float MicLevel { get; private set; }
    public DateTime LastLocalVoice { get; private set; }
    /// <summary>Test: mikrofon yerine sentetik ton gönder.</summary>
    public bool TestTone { get; set; }

    public long AudioPacketsSent { get; private set; }
    public long AudioPacketsReceived { get; private set; }
    public long VideoFramesSent { get; private set; }
    public long VideoFramesReceived { get; private set; }

    /// <summary>(gönderenId, jpeg) — tamamlanan kamera karesi.</summary>
    public event Action<string, byte[]>? VideoFrame;
    /// <summary>Gönderen kamerasını kapattı ya da kareler kesildi.</summary>
    public event Action<string>? VideoStopped;
    /// <summary>Kullanıcıya gösterilecek uyarı (mikrofon açılamadı vb.).</summary>
    public event Action<string>? Notice;

    public void SetOutputDevice(string? name)
    {
        _out?.Dispose();
        _out = null;
        try { _out = new OpenAlOutput(name); _out.SetGain(_volume); OutputError = null; }
        catch (Exception ex) { OutputError = ex.Message; }
    }

    public void SetMicDevice(string? name)
    {
        if (MicDevice == name && _mic != null) return;
        MicDevice = name;
        CloseMic();
        MicError = null;
    }

    /// <summary>İletimi aç/kapat. voiceActivated: açık mikrofon (yalnızca konuşurken gönderir); false: bas-konuş.</summary>
    public void SetTransmit(bool on, bool voiceActivated = true)
    {
        _transmit = on;
        _voiceActivated = voiceActivated;
        if (on) _micIdleSince = DateTime.MaxValue;
        else _micIdleSince = DateTime.UtcNow;
    }

    public bool IsSpeaking(string id)
        => _lastHeard.TryGetValue(id, out var t) && (DateTime.UtcNow - t).TotalMilliseconds < 400;

    public bool LocalSpeaking => _transmit && (DateTime.UtcNow - LastLocalVoice).TotalMilliseconds < 400;

    // ── Kamera ──

    /// <summary>Bir JPEG kamera karesini gönderim için sıraya koyar (her iş parçacığından çağrılabilir).</summary>
    public void SendVideoFrame(byte[] jpeg) => Interlocked.Exchange(ref _pendingVideo, jpeg);

    public void SendVideoOff() { Interlocked.Exchange(ref _pendingVideo, null); _videoOffPending = true; }

    private void FlushVideo()
    {
        if (_videoOffPending)
        {
            _videoOffPending = false;
            _packet[0] = TypeVideoOff;
            try { _ch.SendMedia(_packet, 1, reliable: true); } catch { }
        }
        var jpeg = Interlocked.Exchange(ref _pendingVideo, null);
        if (jpeg == null || jpeg.Length == 0) return;
        int count = (jpeg.Length + VideoChunk - 1) / VideoChunk;
        if (count > 255) return; // çok büyük kare (olmamalı)
        ushort id = ++_videoFrame;
        for (int i = 0; i < count; i++)
        {
            int off = i * VideoChunk, len = Math.Min(VideoChunk, jpeg.Length - off);
            _packet[0] = TypeVideo;
            BinaryPrimitives.WriteUInt16LittleEndian(_packet.AsSpan(1), id);
            _packet[3] = (byte)i;
            _packet[4] = (byte)count;
            Buffer.BlockCopy(jpeg, off, _packet, 5, len);
            try { _ch.SendMedia(_packet, 5 + len, reliable: false); } catch { }
        }
        VideoFramesSent++;
    }

    private sealed class FrameAsm
    {
        public ushort Id;
        public byte[]?[] Parts = Array.Empty<byte[]?>();
        public int Got;
    }

    /// <summary>Gelen kamera parçasını birleştirir; kare tamamlanınca döner (birim testi için public).</summary>
    public static byte[]? Reassemble(Dictionary<string, object> state, string sender, ReadOnlySpan<byte> pkt)
    {
        if (pkt.Length < 6 || pkt[0] != TypeVideo) return null;
        ushort id = BinaryPrimitives.ReadUInt16LittleEndian(pkt[1..]);
        int idx = pkt[3], count = pkt[4];
        if (count == 0 || idx >= count) return null;
        if (!state.TryGetValue(sender, out var o) || o is not FrameAsm a) { a = new FrameAsm(); state[sender] = a; a.Id = (ushort)(id - 1); }
        if (a.Id != id || a.Parts.Length != count)
        {
            // Eski karenin eksik parçaları geldiyse at; yeni kare başlat
            if (a.Parts.Length > 0 && (short)(id - a.Id) < 0) return null;
            a.Id = id; a.Parts = new byte[]?[count]; a.Got = 0;
        }
        if (a.Parts[idx] != null) return null;
        a.Parts[idx] = pkt[5..].ToArray();
        if (++a.Got < count) return null;
        int total = a.Parts.Sum(p => p!.Length);
        var jpeg = new byte[total];
        int pos = 0;
        foreach (var p in a.Parts) { Buffer.BlockCopy(p!, 0, jpeg, pos, p!.Length); pos += p!.Length; }
        a.Parts = Array.Empty<byte[]?>(); a.Got = 0;
        return jpeg;
    }

    private readonly Dictionary<string, object> _asmState = new();

    // ── Döngü ──

    /// <summary>~20-30 ms'de bir çağrılır: mikrofonu okur/gönderir, gelen paketleri işler.</summary>
    public void Pump()
    {
        if (_disposed) return;
        PumpCapture();
        FlushVideo();
        PumpReceive();
        _out?.Recycle();
        ExpireVideo();
    }

    private void EnsureMic()
    {
        if (_mic != null || MicError != null) return;
        try { _mic = new MicCapture(MicDevice); }
        catch (Exception ex)
        {
            MicError = ex.Message;
            Notice?.Invoke("Mikrofon açılamadı: " + ex.Message);
        }
    }

    private void CloseMic()
    {
        _mic?.Dispose();
        _mic = null;
        _pendingCount = 0;
    }

    private void PumpCapture()
    {
        if (TestTone && _transmit)
        {
            // Gerçek zamanlı akışa yakın: her çağrıda geçen süre kadar ton üret
            var now = DateTime.UtcNow;
            int frames = _lastTone == default ? 1 : Math.Clamp((int)((now - _lastTone).TotalMilliseconds / 20), 0, 5);
            if (frames > 0) _lastTone = now;
            for (int f = 0; f < frames; f++)
            {
                for (int i = 0; i < FrameSamples; i++)
                {
                    _pending[i] = (short)(Math.Sin(_testPhase) * 8000);
                    _testPhase += 2 * Math.PI * 440 / SampleRate;
                }
                _pendingCount = FrameSamples;
                ProcessFrames();
            }
            return;
        }

        if (!_transmit)
        {
            if (_mic != null)
            {
                while (_mic.Read(_readBuf) > 0) { } // bekleyen örnekleri at
                if ((DateTime.UtcNow - _micIdleSince).TotalSeconds > 4) CloseMic(); // mikrofon göstergesi sönsün
            }
            MicLevel = 0;
            return;
        }

        EnsureMic();
        if (_mic == null) return;
        int n;
        while ((n = _mic.Read(_readBuf)) > 0)
        {
            int copy = Math.Min(n, _pending.Length - _pendingCount);
            Array.Copy(_readBuf, 0, _pending, _pendingCount, copy);
            _pendingCount += copy;
            ProcessFrames();
        }
    }

    private DateTime _lastTone;

    private void ProcessFrames()
    {
        int offset = 0;
        while (_pendingCount - offset >= FrameSamples)
        {
            var frame = _pending.AsSpan(offset, FrameSamples);
            offset += FrameSamples;
            float level = MicCapture.Rms(frame);
            MicLevel = level;
            var now = DateTime.UtcNow;
            if (!_voiceActivated || TestTone || level >= VoiceThreshold) _gateOpenUntil = now.AddMilliseconds(350);
            if (now > _gateOpenUntil) continue; // sessizlik: gönderme
            LastLocalVoice = now;
            int len = _enc.Encode(frame, FrameSamples, _packet.AsSpan(3), _packet.Length - 3);
            if (len <= 0) continue;
            _packet[0] = TypeAudio;
            BinaryPrimitives.WriteUInt16LittleEndian(_packet.AsSpan(1), _audioSeq++);
            try { _ch.SendMedia(_packet, 3 + len, reliable: false); AudioPacketsSent++; } catch { }
        }
        if (offset > 0)
        {
            Array.Copy(_pending, offset, _pending, 0, _pendingCount - offset);
            _pendingCount -= offset;
        }
    }

    private void PumpReceive()
    {
        int guard = 0;
        while (guard++ < 512 && _ch.TryReceiveMedia(out var from, out var data))
        {
            if (data.Length == 0) continue;
            switch (data[0])
            {
                case TypeAudio when data.Length > 3:
                    AudioPacketsReceived++;
                    _lastHeard[from] = DateTime.UtcNow;
                    if (Deafened || _out == null) break;
                    if (!_dec.TryGetValue(from, out var dec)) _dec[from] = dec = OpusCodecFactory.CreateDecoder(SampleRate, 1, null);
                    int n;
                    try { n = dec.Decode(data.AsSpan(3), _decodeBuf, _decodeBuf.Length, false); } catch { break; }
                    if (n <= 0) break;
                    Buffer.BlockCopy(_decodeBuf, 0, _pcmBytes, 0, n * 2);
                    _out.Queue(from, _pcmBytes, n * 2, SampleRate);
                    break;
                case TypeVideo:
                    var jpeg = Reassemble(_asmState, from, data);
                    if (jpeg != null)
                    {
                        VideoFramesReceived++;
                        _lastVideo[from] = DateTime.UtcNow;
                        VideoFrame?.Invoke(from, jpeg);
                    }
                    break;
                case TypeVideoOff:
                    if (_lastVideo.Remove(from)) VideoStopped?.Invoke(from);
                    break;
            }
        }
    }

    private void ExpireVideo()
    {
        if (_lastVideo.Count == 0) return;
        var now = DateTime.UtcNow;
        foreach (var (id, t) in _lastVideo.ToList())
            if ((now - t).TotalSeconds > 5) { _lastVideo.Remove(id); VideoStopped?.Invoke(id); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseMic();
        _out?.Dispose();
    }
}
