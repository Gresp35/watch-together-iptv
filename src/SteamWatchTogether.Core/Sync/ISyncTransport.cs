namespace SteamWatchTogether.Sync;

public sealed record Member(string Id, string Name, bool IsAuthority);

/// <summary>Oturum ağı soyutlaması: Steam lobisi veya LAN/TCP.</summary>
public interface ISyncTransport : IDisposable
{
    string Kind { get; }
    string LocalId { get; }
    string LocalName { get; }
    bool IsAuthority { get; }
    string AuthorityId { get; }
    IReadOnlyList<Member> Members { get; }
    /// <summary>Paylaşılabilir oturum kodu (lobi ID'si veya ip:port).</summary>
    string SessionCode { get; }

    /// <summary>(gönderenId, gönderenAdı, yük). Kendi gönderdiğimiz mesajlar da geri gelir.</summary>
    event Action<string, string, string>? MessageReceived;
    /// <summary>Üye listesi veya otorite değişti.</summary>
    event Action? MembersChanged;
    /// <summary>Sistem bildirimi (katıldı/ayrıldı vb.).</summary>
    event Action<string>? Notice;
    event Action<string>? Disconnected;

    void Broadcast(string payload);
    /// <summary>Periyodik bakım (Steam: sahip değişikliği kontrolü).</summary>
    void Poll();
}
