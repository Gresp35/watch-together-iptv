using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SteamWatchTogether.Sync;

/// <summary>
/// LAN / doğrudan IP oturumu (Steam yokken yedek mod ve otomatik testler için).
/// Sunucu (host) otoritedir; tüm mesajları herkese (gönderen dahil) iletir. Satır tabanlı JSON çerçeveleri.
/// </summary>
public abstract class TcpTransportBase : ISyncTransport, IMediaChannel
{
    protected sealed class Frame
    {
        public string K { get; set; } = "";       // hello | msg | members | bye
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? P { get; set; }
        public List<Member>? List { get; set; }
        public string? Auth { get; set; }
        public byte[]? B { get; set; }            // media: ikili yük (base64)
    }

    // ── Ses / görüntü ──
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string id, byte[] data)> _media = new();
    public int MaxUnreliablePacket => 1200;
    protected void EnqueueMedia(string id, byte[] data) { if (!Disposed && _media.Count < 2000) _media.Enqueue((id, data)); }
    public bool TryReceiveMedia(out string senderId, out byte[] data)
    {
        if (_media.TryDequeue(out var x)) { senderId = x.id; data = x.data; return true; }
        senderId = ""; data = Array.Empty<byte>(); return false;
    }
    public abstract void SendMedia(byte[] data, int length, bool reliable);

    protected sealed class Backlog { public int Pending; }

    /// <summary>Güvenilmez medya: yazma kuyruğu birikmişse (yavaş bağlantı) paketi at.</summary>
    protected static void WriteMedia(StreamWriter w, SemaphoreSlim sem, Frame f, bool reliable, Backlog b)
    {
        if (!reliable && Volatile.Read(ref b.Pending) > 64) return;
        Interlocked.Increment(ref b.Pending);
        _ = WriteFrameAsync(w, sem, f).ContinueWith(_ => Interlocked.Decrement(ref b.Pending), TaskScheduler.Default);
    }

    protected static byte[] Slice(byte[] data, int length) => length == data.Length ? data : data.AsSpan(0, length).ToArray();

    protected static readonly JsonSerializerOptions JsonOpts = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    protected readonly SynchronizationContext? Ctx;
    protected volatile IReadOnlyList<Member> MembersList = Array.Empty<Member>();
    protected volatile bool Disposed;

    public abstract string Kind { get; }
    public string LocalId { get; }
    public string LocalName { get; }
    public abstract bool IsAuthority { get; }
    public string AuthorityId { get; protected set; } = "";
    public IReadOnlyList<Member> Members => MembersList;
    public abstract string SessionCode { get; }

    public event Action<string, string, string>? MessageReceived;
    public event Action? MembersChanged;
    public event Action<string>? Notice;
    public event Action<string>? Disconnected;

    protected TcpTransportBase(string localName, SynchronizationContext? ctx)
    {
        LocalId = "lan-" + Guid.NewGuid().ToString("N")[..10];
        LocalName = string.IsNullOrWhiteSpace(localName) ? Environment.UserName : localName;
        Ctx = ctx;
    }

    protected void Raise(Action a)
    {
        if (Disposed) return;
        if (Ctx != null) Ctx.Post(_ => { if (!Disposed) a(); }, null); else a();
    }
    protected void RaiseMessage(string id, string name, string p) => Raise(() => MessageReceived?.Invoke(id, name, p));
    protected void RaiseMembers() => Raise(() => MembersChanged?.Invoke());
    protected void RaiseNotice(string s) => Raise(() => Notice?.Invoke(s));
    protected void RaiseDisconnected(string s) => Raise(() => Disconnected?.Invoke(s));

    protected static async Task WriteFrameAsync(StreamWriter w, SemaphoreSlim sem, Frame f)
    {
        var line = JsonSerializer.Serialize(f, JsonOpts);
        await sem.WaitAsync().ConfigureAwait(false);
        try { await w.WriteLineAsync(line).ConfigureAwait(false); await w.FlushAsync().ConfigureAwait(false); }
        finally { sem.Release(); }
    }

    protected static Frame? ParseFrame(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try { return JsonSerializer.Deserialize<Frame>(line, JsonOpts); } catch { return null; }
    }

    public abstract void Broadcast(string payload);
    public virtual void Poll() { }
    public abstract void Dispose();
}

public sealed class TcpHostTransport : TcpTransportBase
{
    private sealed class Peer
    {
        public required TcpClient Client;
        public required StreamWriter Writer;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public string Id = "";
        public string Name = "";
        public readonly Backlog Media = new();
    }

    private readonly TcpListener _listener;
    private readonly List<Peer> _peers = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();

    public override string Kind => "LAN";
    public override bool IsAuthority => true;
    public int Port { get; }
    public override string SessionCode => $"{GetLocalIp()}:{Port}";

    public TcpHostTransport(string localName, int port = 0, SynchronizationContext? ctx = null, bool loopbackOnly = false)
        : base(localName, ctx)
    {
        _listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        AuthorityId = LocalId;
        UpdateMembers();
        _ = AcceptLoop();
    }

    private static string GetLocalIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            s.Connect("8.8.8.8", 65530);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return "127.0.0.1"; }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { break; }
            c.NoDelay = true;
            _ = HandlePeer(c);
        }
    }

    private async Task HandlePeer(TcpClient c)
    {
        var stream = c.GetStream();
        var reader = new StreamReader(stream, new UTF8Encoding(false));
        var peer = new Peer { Client = c, Writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" } };
        try
        {
            var hello = ParseFrame(await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false));
            if (hello?.K != "hello" || string.IsNullOrEmpty(hello.Id)) { c.Dispose(); return; }
            peer.Id = hello.Id; peer.Name = hello.Name ?? "?";
            lock (_gate) _peers.Add(peer);
            UpdateMembers();
            await SendMembersToAll().ConfigureAwait(false);
            RaiseNotice($"{peer.Name} katıldı");

            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null) break;
                var f = ParseFrame(line);
                if (f?.K == "msg" && f.P != null) await Relay(peer.Id, peer.Name, f.P).ConfigureAwait(false);
                else if (f?.K == "media" && f.B != null) { EnqueueMedia(peer.Id, f.B); ForwardMedia(peer, f.B, reliable: false); }
                else if (f?.K == "bye") break;
            }
        }
        catch { }
        finally
        {
            bool removed;
            lock (_gate) removed = _peers.Remove(peer);
            try { c.Dispose(); } catch { }
            if (removed && !_cts.IsCancellationRequested)
            {
                UpdateMembers();
                RaiseNotice($"{peer.Name} ayrıldı");
                try { await SendMembersToAll().ConfigureAwait(false); } catch { }
            }
        }
    }

    private void UpdateMembers()
    {
        var list = new List<Member> { new(LocalId, LocalName, true) };
        lock (_gate) list.AddRange(_peers.Select(p => new Member(p.Id, p.Name, false)));
        MembersList = list;
        RaiseMembers();
    }

    private async Task SendMembersToAll()
    {
        var f = new Frame { K = "members", List = MembersList.ToList(), Auth = LocalId };
        List<Peer> peers; lock (_gate) peers = _peers.ToList();
        foreach (var p in peers) { try { await WriteFrameAsync(p.Writer, p.WriteLock, f).ConfigureAwait(false); } catch { } }
    }

    private async Task Relay(string fromId, string fromName, string payload)
    {
        RaiseMessage(fromId, fromName, payload);
        var f = new Frame { K = "msg", Id = fromId, Name = fromName, P = payload };
        List<Peer> peers; lock (_gate) peers = _peers.ToList();
        foreach (var p in peers) { try { await WriteFrameAsync(p.Writer, p.WriteLock, f).ConfigureAwait(false); } catch { } }
    }

    public override void Broadcast(string payload) => _ = Relay(LocalId, LocalName, payload);

    private void ForwardMedia(Peer? from, byte[] data, bool reliable)
    {
        var f = new Frame { K = "media", Id = from?.Id ?? LocalId, B = data };
        List<Peer> peers; lock (_gate) peers = _peers.ToList();
        foreach (var p in peers) if (!ReferenceEquals(p, from)) { try { WriteMedia(p.Writer, p.WriteLock, f, reliable, p.Media); } catch { } }
    }

    public override void SendMedia(byte[] data, int length, bool reliable) { if (!Disposed) ForwardMedia(null, Slice(data, length), reliable); }

    public override void Dispose()
    {
        if (Disposed) return;
        Disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        lock (_gate) { foreach (var p in _peers) { try { p.Client.Dispose(); } catch { } } _peers.Clear(); }
    }
}

public sealed class TcpClientTransport : TcpTransportBase
{
    private readonly TcpClient _client;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly string _address;
    private readonly Backlog _mediaBacklog = new();

    public override string Kind => "LAN";
    public override bool IsAuthority => false;
    public override string SessionCode => _address;

    private TcpClientTransport(string localName, TcpClient client, string address, SynchronizationContext? ctx) : base(localName, ctx)
    {
        _client = client;
        _address = address;
        _writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { NewLine = "\n" };
    }

    public static async Task<TcpClientTransport> ConnectAsync(string address, string localName, SynchronizationContext? ctx = null, int timeoutMs = 8000)
    {
        var (host, port) = ParseAddress(address);
        var c = new TcpClient { NoDelay = true };
        using (var cts = new CancellationTokenSource(timeoutMs))
        {
            try { await c.ConnectAsync(host, port, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { c.Dispose(); throw new TimeoutException($"{address} adresine bağlanılamadı (zaman aşımı)."); }
        }
        var t = new TcpClientTransport(localName, c, address, ctx);
        await WriteFrameAsync(t._writer, t._writeLock, new Frame { K = "hello", Id = t.LocalId, Name = t.LocalName }).ConfigureAwait(false);
        _ = t.ReadLoop();
        return t;
    }

    public static (string host, int port) ParseAddress(string address)
    {
        address = address.Trim();
        int idx = address.LastIndexOf(':');
        if (idx <= 0 || !int.TryParse(address[(idx + 1)..], out var port) || port <= 0 || port > 65535)
            throw new FormatException("Adres 'ip:port' biçiminde olmalı (ör. 192.168.1.5:27500).");
        return (address[..idx], port);
    }

    private async Task ReadLoop()
    {
        var reader = new StreamReader(_client.GetStream(), new UTF8Encoding(false));
        string reason = "Sunucu bağlantıyı kapattı.";
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line == null) break;
                var f = ParseFrame(line);
                if (f == null) continue;
                if (f.K == "msg" && f.P != null) RaiseMessage(f.Id ?? "", f.Name ?? "?", f.P);
                else if (f.K == "media" && f.B != null) EnqueueMedia(f.Id ?? "", f.B);
                else if (f.K == "members" && f.List != null)
                {
                    var before = MembersList.Select(m => m.Id).ToHashSet();
                    MembersList = f.List;
                    AuthorityId = f.Auth ?? "";
                    foreach (var m in f.List.Where(m => !before.Contains(m.Id) && m.Id != LocalId && before.Count > 0)) RaiseNotice($"{m.Name} katıldı");
                    var now = f.List.Select(m => m.Id).ToHashSet();
                    foreach (var id in before.Where(id => !now.Contains(id))) RaiseNotice("Bir üye ayrıldı");
                    RaiseMembers();
                }
            }
        }
        catch (Exception ex) { reason = "Bağlantı koptu: " + ex.Message; }
        if (!Disposed) RaiseDisconnected(reason);
    }

    public override void Broadcast(string payload)
        => _ = WriteFrameAsync(_writer, _writeLock, new Frame { K = "msg", P = payload }).ContinueWith(_ => { }, TaskScheduler.Default);

    public override void SendMedia(byte[] data, int length, bool reliable)
    {
        if (!Disposed) WriteMedia(_writer, _writeLock, new Frame { K = "media", B = Slice(data, length) }, reliable, _mediaBacklog);
    }

    public override void Dispose()
    {
        if (Disposed) return;
        Disposed = true;
        try { WriteFrameAsync(_writer, _writeLock, new Frame { K = "bye" }).Wait(500); } catch { }
        _cts.Cancel();
        try { _client.Dispose(); } catch { }
    }
}
