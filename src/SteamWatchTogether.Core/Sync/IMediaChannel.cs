namespace SteamWatchTogether.Sync;

/// <summary>
/// Ses ve kamera paketleri için ikili kanal (Steam P2P ya da LAN TCP). Paketler gönderene geri gelmez.
/// Alım çekme (poll) modeliyle yapılır; <see cref="TryReceiveMedia"/> herhangi bir iş parçacığından çağrılabilir.
/// </summary>
public interface IMediaChannel
{
    /// <summary>Paket boyut sınırı (Steam güvenilmez P2P: 1200 bayt).</summary>
    int MaxUnreliablePacket { get; }
    /// <summary>Odadaki diğer herkese gönderir. reliable=false: gecikirse düşebilir (ses/görüntü).</summary>
    void SendMedia(byte[] data, int length, bool reliable);
    bool TryReceiveMedia(out string senderId, out byte[] data);
}
