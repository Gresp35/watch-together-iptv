using Steamworks;

namespace SteamWatchTogether.Voice;

/// <summary>
/// Steam Voice ile sesli sohbet: mikrofon Steam tarafından kaydedilip sıkıştırılır, lobi üyelerine Steam P2P (relay) ile
/// gönderilir; gelen ses açılıp OpenAL (Windows + macOS) ile her konuşmacı için ayrı kaynakta çalınır.
/// </summary>
public sealed class SteamVoiceChat : IDisposable
{
    private const int VoiceChannel = 1;
    private readonly Func<IEnumerable<SteamId>> _members;
    private readonly int _rate;
    private readonly OpenAlOutput? _out;
    private readonly Dictionary<ulong, DateTime> _lastHeard = new();
    private readonly MemoryStream _decodeBuf = new();
    private bool _transmit;
    private bool _disposed;
    private float _volume = 1f;

    public bool Deafened { get; set; }
    public float OutputVolume { get => _volume; set { _volume = Math.Clamp(value, 0f, 1f); _out?.SetGain(_volume); } }
    public bool IsTransmitting => _transmit;
    public DateTime LastLocalVoice { get; private set; }
    /// <summary>Ses çıkışı açılamadıysa nedeni (sohbet yine de gönderir).</summary>
    public string? OutputError { get; }

    public SteamVoiceChat(Func<IEnumerable<SteamId>> members)
    {
        _members = members;
        int rate = (int)SteamUser.OptimalSampleRate;
        if (rate < 8000 || rate > 48000) rate = 24000;
        SteamUser.SampleRate = (uint)rate;
        _rate = rate;
        try { _out = new OpenAlOutput(); }
        catch (Exception ex) { OutputError = ex.Message; }
        SteamNetworking.OnP2PSessionRequest += OnSessionRequest;
    }

    private void OnSessionRequest(SteamId id)
    {
        if (_members().Contains(id)) SteamNetworking.AcceptP2PSessionWithUser(id);
    }

    /// <summary>Mikrofon iletimini aç/kapat (açık mikrofon veya bas-konuş).</summary>
    public void SetTransmit(bool on)
    {
        if (_transmit == on) return;
        _transmit = on;
        SteamUser.VoiceRecord = on;
    }

    public bool IsSpeaking(ulong id)
        => _lastHeard.TryGetValue(id, out var t) && (DateTime.UtcNow - t).TotalMilliseconds < 400;

    /// <summary>~20-40 ms'de bir UI iş parçacığından çağrılır.</summary>
    public void Pump()
    {
        if (_disposed) return;
        var me = SteamClient.SteamId;
        if (_transmit && SteamUser.HasVoiceData)
        {
            var data = SteamUser.ReadVoiceDataBytes();
            if (data != null && data.Length > 0)
            {
                LastLocalVoice = DateTime.UtcNow;
                foreach (var id in _members())
                    if (id != me) SteamNetworking.SendP2PPacket(id, data, data.Length, VoiceChannel, P2PSend.UnreliableNoDelay);
            }
        }
        int guard = 0;
        while (guard++ < 64 && SteamNetworking.IsP2PPacketAvailable(VoiceChannel))
        {
            var pkt = SteamNetworking.ReadP2PPacket(VoiceChannel);
            if (!pkt.HasValue) break;
            var p = pkt.Value;
            if (Deafened || p.Data == null || p.Data.Length == 0) continue;
            _decodeBuf.SetLength(0);
            int n;
            try { n = SteamUser.DecompressVoice(p.Data, _decodeBuf); } catch { continue; }
            if (n <= 0) continue;
            _out?.Queue(p.SteamId.Value, _decodeBuf.GetBuffer(), (int)_decodeBuf.Length, _rate);
            _lastHeard[p.SteamId.Value] = DateTime.UtcNow;
        }
        _out?.Recycle();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SteamNetworking.OnP2PSessionRequest -= OnSessionRequest;
        try { SteamUser.VoiceRecord = false; } catch { }
        _out?.Dispose();
        foreach (var id in _members()) { try { SteamNetworking.CloseP2PSessionWithUser(id); } catch { } }
    }
}
