using Steamworks;
using Steamworks.Data;

namespace SteamWatchTogether.Sync;

/// <summary>Steam istemcisi (Spacewar AppID 480) başlatma ve geri çağrı pompası.</summary>
public static class SteamService
{
    public const uint AppId = 480;
    public static bool IsInitialized { get; private set; }
    public static string? InitError { get; private set; }

    public static bool TryInit()
    {
        if (IsInitialized) return true;
        try
        {
            // asyncCallbacks:false => geri çağrılar UI zamanlayıcısındaki RunCallbacks ile UI iş parçacığında çalışır.
            SteamClient.Init(AppId, false);
            IsInitialized = SteamClient.IsValid;
            InitError = IsInitialized ? null : "Steam istemcisi geçersiz.";
            if (IsInitialized)
            {
                try { SteamNetworking.AllowP2PPacketRelay(true); } catch { }
            }
        }
        catch (Exception ex)
        {
            IsInitialized = false;
            InitError = ex.Message;
        }
        return IsInitialized;
    }

    public static void RunCallbacks()
    {
        if (!IsInitialized) return;
        try { SteamClient.RunCallbacks(); } catch { }
    }

    public static void Shutdown()
    {
        if (!IsInitialized) return;
        try { SteamClient.Shutdown(); } catch { }
        IsInitialized = false;
    }

    public static string LocalName => IsInitialized ? SteamClient.Name : Environment.UserName;

    /// <summary>Steam "+connect_lobby 1234" başlatma argümanını bulur.</summary>
    public static ulong? ParseConnectLobby(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals("+connect_lobby", StringComparison.OrdinalIgnoreCase) && ulong.TryParse(args[i + 1], out var id))
                return id;
        return null;
    }
}

/// <summary>Steam lobisi üzerinden senkronizasyon. Lobi sahibi otoritedir; mesajlar lobi sohbeti ile taşınır.</summary>
public sealed class SteamLobbyTransport : ISyncTransport, IMediaChannel
{
    /// <summary>Ses/kamera paketlerinin Steam P2P kanalı.</summary>
    public const int MediaChannel = 1;
    public const string LobbyTag = "swt_iptv";
    private Lobby _lobby;
    private readonly MessageFragmenter _frag = new(3500);
    private ulong _lastOwner;
    private bool _disposed;
    private IReadOnlyList<Member> _members = Array.Empty<Member>();

    public string Kind => "Steam";
    public Lobby Lobby => _lobby;
    public string LocalId => SteamClient.SteamId.Value.ToString();
    public string LocalName => SteamClient.Name;
    public bool IsAuthority => _lobby.Owner.Id == SteamClient.SteamId;
    public string AuthorityId => _lobby.Owner.Id.Value.ToString();
    public IReadOnlyList<Member> Members => _members;
    /// <summary>Kısa, okunabilir oda kodu (ör. K7M2QX). Eski sürümle uyum için yoksa lobi ID'si.</summary>
    public string SessionCode => RoomCode;
    public string RoomCode { get; private set; } = "";
    public ulong LobbyId => _lobby.Id.Value;
    public IEnumerable<SteamId> MemberIds => _lobby.Members.Select(m => m.Id);

    public event Action<string, string, string>? MessageReceived;
    public event Action? MembersChanged;
    public event Action<string>? Notice;
#pragma warning disable CS0067 // Steam lobisi kendi kendine "kopmaz"; ayrılma Dispose ile olur.
    public event Action<string>? Disconnected;
#pragma warning restore CS0067

    private SteamLobbyTransport(Lobby lobby)
    {
        _lobby = lobby;
        _lastOwner = lobby.Owner.Id.Value;
        var code = lobby.GetData(CodeKey);
        RoomCode = string.IsNullOrEmpty(code) ? lobby.Id.Value.ToString() : code;
        SteamMatchmaking.OnChatMessage += OnChat;
        SteamMatchmaking.OnLobbyMemberJoined += OnJoined;
        SteamMatchmaking.OnLobbyMemberLeave += OnLeft;
        SteamMatchmaking.OnLobbyMemberDisconnected += OnLeft;
        SteamMatchmaking.OnLobbyMemberKicked += OnKicked;
        SteamMatchmaking.OnLobbyDataChanged += OnData;
        SteamNetworking.OnP2PSessionRequest += OnSessionRequest;
        RefreshMembers();
    }

    // ── Ses / görüntü (Steam P2P, relay üzerinden NAT sorunsuz) ──
    public int MaxUnreliablePacket => 1200;

    private void OnSessionRequest(SteamId id)
    {
        if (_disposed) return;
        if (_lobby.Members.Any(m => m.Id == id)) SteamNetworking.AcceptP2PSessionWithUser(id);
    }

    public void SendMedia(byte[] data, int length, bool reliable)
    {
        if (_disposed) return;
        var me = SteamClient.SteamId;
        foreach (var m in _lobby.Members)
            if (m.Id != me) SteamNetworking.SendP2PPacket(m.Id, data, length, MediaChannel, reliable ? P2PSend.Reliable : P2PSend.UnreliableNoDelay);
    }

    public bool TryReceiveMedia(out string senderId, out byte[] data)
    {
        senderId = ""; data = Array.Empty<byte>();
        while (!_disposed && SteamNetworking.IsP2PPacketAvailable(MediaChannel))
        {
            var pkt = SteamNetworking.ReadP2PPacket(MediaChannel);
            if (!pkt.HasValue) return false;
            var p = pkt.Value;
            if (p.Data == null || p.Data.Length == 0) continue;
            senderId = p.SteamId.Value.ToString();
            data = p.Data;
            return true;
        }
        return false;
    }

    public static async Task<SteamLobbyTransport> CreateAsync(int maxMembers = 16)
    {
        var lobby = await SteamMatchmaking.CreateLobbyAsync(maxMembers);
        if (!lobby.HasValue) throw new InvalidOperationException("Steam lobisi oluşturulamadı.");
        var l = lobby.Value;
        l.SetPublic();
        l.SetJoinable(true);
        l.SetData(LobbyTag, "1");
        l.SetData("host", SteamClient.Name);
        l.SetData(CodeKey, Sync.RoomCode.Generate());
        return new SteamLobbyTransport(l);
    }

    public const string CodeKey = "swt_code";

    /// <summary>Oda koduyla (K7M2QX) ya da uzun lobi ID'siyle katılır.</summary>
    public static async Task<SteamLobbyTransport> JoinByCodeAsync(string input)
        => await JoinAsync(await FindByCodeAsync(input));

    /// <summary>Kodu Steam lobi listesinde arar (dünya geneli, AppID 480 içinde yalnızca bu uygulamanın lobileri).</summary>
    public static async Task<ulong> FindByCodeAsync(string input)
    {
        var norm = Sync.RoomCode.Normalize(input);
        if (norm.Length == 0) throw new InvalidOperationException("Oda kodunu yaz.");
        if (Sync.RoomCode.IsLobbyId(norm, out var id)) return id;
        if (!Sync.RoomCode.IsValid(norm)) throw new InvalidOperationException("Oda kodu 6 karakter olmalı (ör. K7M2QX).");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var found = await SteamMatchmaking.LobbyList
                .FilterDistanceWorldwide()
                .WithKeyValue(LobbyTag, "1")
                .WithKeyValue(CodeKey, norm)
                .WithMaxResults(5)
                .RequestAsync();
            var lobby = found?.FirstOrDefault(l => l.Id.Value != 0);
            if (lobby != null && lobby.Value.Id.Value != 0) return lobby.Value.Id.Value;
            await Task.Delay(1500); // yeni kurulan lobi listeye birkaç saniyede düşebilir
        }
        throw new InvalidOperationException($"'{Sync.RoomCode.Pretty(norm)}' kodlu oda bulunamadı. Kodu kontrol et; oda kapanmış olabilir.");
    }

    public static async Task<SteamLobbyTransport> JoinAsync(ulong lobbyId)
    {
        var lobby = await SteamMatchmaking.JoinLobbyAsync(lobbyId);
        if (!lobby.HasValue) throw new InvalidOperationException("Lobiye katılınamadı (kod yanlış, lobi dolu ya da kapanmış).");
        var l = lobby.Value;
        if (l.GetData(LobbyTag) != "1")
        {
            l.Leave();
            throw new InvalidOperationException("Bu lobi bir Steam Watch Together lobisi değil.");
        }
        return new SteamLobbyTransport(l);
    }

    private bool Mine(Lobby l) => !_disposed && l.Id == _lobby.Id;

    private void OnChat(Lobby l, Friend f, string msg)
    {
        if (!Mine(l)) return;
        var full = _frag.Accept(f.Id.Value.ToString(), msg);
        if (full != null) MessageReceived?.Invoke(f.Id.Value.ToString(), f.Name, full);
    }

    private void OnJoined(Lobby l, Friend f)
    {
        if (!Mine(l)) return;
        RefreshMembers();
        Notice?.Invoke($"{f.Name} katıldı");
        MembersChanged?.Invoke();
    }

    private void OnLeft(Lobby l, Friend f)
    {
        if (!Mine(l)) return;
        RefreshMembers();
        Notice?.Invoke($"{f.Name} ayrıldı");
        MembersChanged?.Invoke();
    }

    private void OnKicked(Lobby l, Friend f, Friend by) => OnLeft(l, f);

    private void OnData(Lobby l)
    {
        if (!Mine(l)) return;
        Poll();
    }

    private void RefreshMembers()
    {
        var owner = _lobby.Owner.Id;
        _members = _lobby.Members.Select(m => new Member(m.Id.Value.ToString(), m.Name, m.Id == owner)).ToList();
    }

    public void Poll()
    {
        if (_disposed) return;
        var owner = _lobby.Owner.Id.Value;
        if (owner != _lastOwner)
        {
            _lastOwner = owner;
            RefreshMembers();
            MembersChanged?.Invoke();
        }
    }

    public void Broadcast(string payload)
    {
        if (_disposed) return;
        foreach (var chunk in _frag.Split(payload)) _lobby.SendChatString(chunk);
    }

    public bool InviteFriend(SteamId id) => _lobby.InviteFriend(id);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SteamMatchmaking.OnChatMessage -= OnChat;
        SteamMatchmaking.OnLobbyMemberJoined -= OnJoined;
        SteamMatchmaking.OnLobbyMemberLeave -= OnLeft;
        SteamMatchmaking.OnLobbyMemberDisconnected -= OnLeft;
        SteamMatchmaking.OnLobbyMemberKicked -= OnKicked;
        SteamMatchmaking.OnLobbyDataChanged -= OnData;
        SteamNetworking.OnP2PSessionRequest -= OnSessionRequest;
        try { foreach (var m in _lobby.Members) if (m.Id != SteamClient.SteamId) SteamNetworking.CloseP2PSessionWithUser(m.Id); } catch { }
        try { _lobby.Leave(); } catch { }
    }
}

/// <summary>Tek kişilik (oturumsuz) mod: aynı motor, ağ yok.</summary>
public sealed class LocalTransport : ISyncTransport
{
    public LocalTransport(string name) { LocalName = name; _members = new[] { new Member(LocalId, name, true) }; }
    private readonly IReadOnlyList<Member> _members;
    public string Kind => "Solo";
    public string LocalId => "local";
    public string LocalName { get; }
    public bool IsAuthority => true;
    public string AuthorityId => LocalId;
    public IReadOnlyList<Member> Members => _members;
    public string SessionCode => "";
    public event Action<string, string, string>? MessageReceived;
#pragma warning disable CS0067
    public event Action? MembersChanged;
    public event Action<string>? Notice;
    public event Action<string>? Disconnected;
#pragma warning restore CS0067
    public void Broadcast(string payload) => MessageReceived?.Invoke(LocalId, LocalName, payload);
    public void Poll() { }
    public void Dispose() { }
}
