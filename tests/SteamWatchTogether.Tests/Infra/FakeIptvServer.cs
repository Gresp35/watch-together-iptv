using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web;

namespace SteamWatchTogether.Tests.Infra;

/// <summary>
/// Yerel sahte IPTV paneli: Xtream player_api.php, get.php (M3U), ve HTTP Range destekli video akışı.
/// Kimlik bilgileri: kullanıcı "demo", şifre "p@ss word" (kaçış karakterlerini de test eder).
/// </summary>
public sealed class FakeIptvServer : IDisposable
{
    public const string User = "demo";
    public const string Pass = "p@ss word";
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string LongVideo { get; }
    public string ShortVideo { get; }
    public int RequestCount;
    public readonly List<string> Paths = new();

    public FakeIptvServer()
    {
        LongVideo = TestVideo.Get(90);
        ShortVideo = TestVideo.Get(6);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Loop();
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Task.Run(() => Handle(c));
        }
    }

    private static string Enc(string s) => Uri.EscapeDataString(s);
    private string Cred => $"{Enc(User)}/{Enc(Pass)}";

    public string M3uText() => $"""
        #EXTM3U x-tvg-url="http://epg"
        #EXTINF:-1 tvg-id="trt1" tvg-name="TRT 1" tvg-logo="http://logo/trt1.png" group-title="Ulusal",TRT 1 HD
        {BaseUrl}/live/{Cred}/101.ts
        #EXTINF:-1 tvg-id="spor" group-title="Spor",Spor Kanalı, Canlı
        {BaseUrl}/live/{Cred}/102.ts
        #EXTINF:-1 group-title="Filmler",Test Filmi (2024)
        {BaseUrl}/movie/{Cred}/201.avi
        #EXTINF:-1 group-title="Test Dizisi",Test Dizisi S01 E02
        {BaseUrl}/series/{Cred}/302.avi
        #EXTINF:-1 group-title="Test Dizisi",Test Dizisi S01 E01
        {BaseUrl}/series/{Cred}/301.avi
        """;

    private string Json(string action, HttpUtilityQuery q)
    {
        switch (action)
        {
            case "":
                return $$$"""{"user_info":{"username":"demo","auth":1,"status":"Active","exp_date":"1924988399","max_connections":"2","active_cons":0},"server_info":{"url":"127.0.0.1","port":"{{{Port}}}"}}""";
            case "get_live_categories":
                return """[{"category_id":"1","category_name":"Ulusal","parent_id":0},{"category_id":"2","category_name":"Spor","parent_id":0}]""";
            case "get_live_streams":
                return """[{"num":1,"name":"TRT 1 HD","stream_type":"live","stream_id":101,"stream_icon":"","epg_channel_id":"trt1","category_id":"1"},{"num":2,"name":"Show TV","stream_type":"live","stream_id":"103","category_id":"1"},{"num":3,"name":"Spor Kanalı","stream_type":"live","stream_id":102,"category_id":"2"}]""";
            case "get_vod_categories":
                return """[{"category_id":"10","category_name":"Aksiyon"}]""";
            case "get_vod_streams":
                return """[{"num":1,"name":"Uzun Test Filmi","stream_type":"movie","stream_id":201,"category_id":"10","container_extension":"avi","rating":"7.5"},{"num":2,"name":"Kısa Film","stream_id":"202","category_id":"10","container_extension":"avi"}]""";
            case "get_series_categories":
                return """[{"category_id":"20","category_name":"Yerli Diziler"}]""";
            case "get_series":
                return """[{"num":1,"name":"Test Dizisi","series_id":300,"cover":"","plot":"Deneme","category_id":"20"}]""";
            case "get_series_info":
                if (q.Get("series_id") != "300") return """{"info":{},"episodes":[]}""";
                return """{"seasons":[],"info":{"name":"Test Dizisi"},"episodes":{"2":[{"id":"303","episode_num":1,"title":"Test Dizisi - S02E01 - Yeni Sezon","container_extension":"avi","season":2}],"1":[{"id":"302","episode_num":"2","title":"İkinci Bölüm","container_extension":"avi","season":"1"},{"id":"301","episode_num":1,"title":"","container_extension":"avi","season":1}]}}""";
        }
        return "[]";
    }

    private sealed class HttpUtilityQuery
    {
        private readonly System.Collections.Specialized.NameValueCollection _q;
        public HttpUtilityQuery(string query) => _q = HttpUtility.ParseQueryString(query);
        public string? Get(string k) => _q[k];
    }

    private async Task Handle(TcpClient c)
    {
        using (c)
        {
            try
            {
                var stream = c.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                if (requestLine == null) return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    int i = line.IndexOf(':');
                    if (i > 0) headers[line[..i].Trim()] = line[(i + 1)..].Trim();
                }
                var parts = requestLine.Split(' ');
                var target = parts.Length > 1 ? parts[1] : "/";
                Interlocked.Increment(ref RequestCount);
                lock (Paths) Paths.Add(target);
                int qi = target.IndexOf('?');
                var path = Uri.UnescapeDataString(qi >= 0 ? target[..qi] : target);
                var q = new HttpUtilityQuery(qi >= 0 ? target[(qi + 1)..] : "");

                if (path == "/player_api.php")
                {
                    if (q.Get("username") != User || q.Get("password") != Pass) { await Text(stream, 200, """{"user_info":{"auth":0}}""", "application/json"); return; }
                    await Text(stream, 200, Json(q.Get("action") ?? "", q), "application/json");
                    return;
                }
                if (path == "/get.php")
                {
                    if (q.Get("username") != User || q.Get("password") != Pass) { await Text(stream, 401, "unauthorized", "text/plain"); return; }
                    await Text(stream, 200, M3uText(), "audio/x-mpegurl");
                    return;
                }
                if (path == "/list.m3u") { await Text(stream, 200, M3uText(), "audio/x-mpegurl"); return; }

                var seg = path.Trim('/').Split('/');
                if (seg.Length == 4 && seg[0] is "live" or "movie" or "series")
                {
                    if (seg[1] != User || seg[2] != Pass) { await Text(stream, 403, "forbidden", "text/plain"); return; }
                    var id = Path.GetFileNameWithoutExtension(seg[3]);
                    string file = id == "205" ? TestVideo.GetMultiTrackMkv() : seg[0] == "series" || id == "202" ? ShortVideo : LongVideo;
                    await SendFile(stream, file, headers.TryGetValue("Range", out var r) ? r : null, head: parts[0] == "HEAD");
                    return;
                }
                await Text(stream, 404, "not found", "text/plain");
            }
            catch { }
        }
    }

    private static async Task Text(NetworkStream s, int code, string body, string type)
    {
        var b = Encoding.UTF8.GetBytes(body);
        var h = $"HTTP/1.1 {code} {(code == 200 ? "OK" : "ERR")}\r\nContent-Type: {type}; charset=utf-8\r\nContent-Length: {b.Length}\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(h));
        await s.WriteAsync(b);
    }

    private static async Task SendFile(NetworkStream s, string file, string? range, bool head)
    {
        long len = new FileInfo(file).Length;
        long start = 0, end = len - 1;
        int code = 200;
        if (range != null && range.StartsWith("bytes="))
        {
            var r = range[6..].Split('-');
            if (long.TryParse(r[0], out var st)) start = st;
            if (r.Length > 1 && long.TryParse(r[1], out var en)) end = Math.Min(en, len - 1);
            code = 206;
        }
        if (start >= len) { await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{len}\r\nConnection: close\r\n\r\n")); return; }
        long count = end - start + 1;
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {(code == 206 ? "Partial Content" : "OK")}\r\n");
        sb.Append("Content-Type: video/x-msvideo\r\nAccept-Ranges: bytes\r\n");
        sb.Append($"Content-Length: {count}\r\n");
        if (code == 206) sb.Append($"Content-Range: bytes {start}-{end}/{len}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (head) return;
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Position = start;
        var buf = new byte[64 * 1024];
        while (count > 0)
        {
            int n = await fs.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, count)));
            if (n <= 0) break;
            await s.WriteAsync(buf.AsMemory(0, n));
            count -= n;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }
}
