using System.Globalization;
using System.Text.Json;
using System.Web;

namespace SteamWatchTogether.Iptv;

public sealed class XtreamException : Exception
{
    public XtreamException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed record XtreamAccount(string Status, DateTimeOffset? ExpiresAt, int MaxConnections, int ActiveConnections);

/// <summary>Xtream Codes player_api.php istemcisi.</summary>
public sealed class XtreamClient
{
    private readonly HttpClient _http;
    public string BaseUrl { get; }
    public string Username { get; }
    public string Password { get; }
    public string LiveExtension { get; set; } = "ts";

    public XtreamClient(string server, string username, string password, HttpClient http)
    {
        BaseUrl = NormalizeServer(server);
        Username = username.Trim();
        Password = password.Trim();
        _http = http;
    }

    public static string NormalizeServer(string server)
    {
        server = (server ?? "").Trim();
        if (server.Length == 0) throw new XtreamException("Sunucu adresi boş.");
        if (!server.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !server.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            server = "http://" + server;
        var uri = new Uri(server);
        // player_api.php / get.php gibi bir yol yapıştırıldıysa kökü al
        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>"http://host:port/get.php?username=u&amp;password=p&amp;type=m3u_plus" biçimindeki bir M3U adresinden Xtream bilgilerini çıkarır.</summary>
    public static bool TryParseFromM3uUrl(string url, out string server, out string user, out string pass)
    {
        server = user = pass = "";
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return false;
        var q = HttpUtility.ParseQueryString(uri.Query);
        var u = q["username"]; var p = q["password"];
        if (string.IsNullOrEmpty(u) || string.IsNullOrEmpty(p)) return false;
        server = uri.GetLeftPart(UriPartial.Authority);
        user = u; pass = p;
        return true;
    }

    private string ApiUrl(string? action, string? extra = null)
    {
        var url = $"{BaseUrl}/player_api.php?username={Uri.EscapeDataString(Username)}&password={Uri.EscapeDataString(Password)}";
        if (action != null) url += "&action=" + action;
        if (extra != null) url += "&" + extra;
        return url;
    }

    private async Task<JsonElement> GetJsonAsync(string url, CancellationToken ct)
    {
        string text;
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new XtreamException($"Sunucu HTTP {(int)resp.StatusCode} döndürdü.");
            text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (XtreamException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw new XtreamException("Sunucuya bağlanılamadı: " + ex.Message, ex); }

        if (string.IsNullOrWhiteSpace(text)) return default;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex) { throw new XtreamException("Sunucu geçersiz JSON döndürdü.", ex); }
    }

    public async Task<XtreamAccount> AuthenticateAsync(CancellationToken ct = default)
    {
        var root = await GetJsonAsync(ApiUrl(null), ct).ConfigureAwait(false);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("user_info", out var ui) || ui.ValueKind != JsonValueKind.Object)
            throw new XtreamException("Giriş başarısız: kullanıcı adı/şifre hatalı ya da sunucu Xtream değil.");
        var auth = Str(ui, "auth");
        if (auth == "0") throw new XtreamException("Giriş başarısız: kullanıcı adı veya şifre hatalı.");
        var status = Str(ui, "status") ?? "?";
        DateTimeOffset? exp = null;
        if (long.TryParse(Str(ui, "exp_date"), out var unix) && unix > 0) exp = DateTimeOffset.FromUnixTimeSeconds(unix);
        int.TryParse(Str(ui, "max_connections"), out var maxc);
        int.TryParse(Str(ui, "active_cons"), out var act);
        if (!status.Equals("Active", StringComparison.OrdinalIgnoreCase))
            throw new XtreamException($"Hesap durumu: {status}");
        return new XtreamAccount(status, exp, maxc, act);
    }

    public async Task<Dictionary<string, string>> GetCategoriesAsync(string action, CancellationToken ct = default)
    {
        var root = await GetJsonAsync(ApiUrl(action), ct).ConfigureAwait(false);
        var map = new Dictionary<string, string>();
        if (root.ValueKind != JsonValueKind.Array) return map;
        foreach (var c in root.EnumerateArray())
        {
            var id = Str(c, "category_id"); var name = Str(c, "category_name");
            if (id != null) map[id] = name ?? id;
        }
        return map;
    }

    public async Task<List<MediaItem>> GetLiveStreamsAsync(CancellationToken ct = default)
    {
        var cats = await GetCategoriesAsync("get_live_categories", ct).ConfigureAwait(false);
        var root = await GetJsonAsync(ApiUrl("get_live_streams"), ct).ConfigureAwait(false);
        var list = new List<MediaItem>();
        if (root.ValueKind != JsonValueKind.Array) return list;
        foreach (var s in root.EnumerateArray())
        {
            var id = Str(s, "stream_id"); if (id == null) continue;
            list.Add(new MediaItem
            {
                Id = id,
                Kind = MediaKind.Live,
                Title = Str(s, "name") ?? id,
                Logo = Str(s, "stream_icon"),
                TvgId = Str(s, "epg_channel_id"),
                Group = CatName(cats, Str(s, "category_id")),
                Url = LiveUrl(id)
            });
        }
        return list;
    }

    public async Task<List<MediaItem>> GetMoviesAsync(CancellationToken ct = default)
    {
        var cats = await GetCategoriesAsync("get_vod_categories", ct).ConfigureAwait(false);
        var root = await GetJsonAsync(ApiUrl("get_vod_streams"), ct).ConfigureAwait(false);
        var list = new List<MediaItem>();
        if (root.ValueKind != JsonValueKind.Array) return list;
        foreach (var s in root.EnumerateArray())
        {
            var id = Str(s, "stream_id"); if (id == null) continue;
            var ext = Str(s, "container_extension") ?? "mp4";
            list.Add(new MediaItem
            {
                Id = id,
                Kind = MediaKind.Movie,
                Title = Str(s, "name") ?? id,
                Logo = Str(s, "stream_icon"),
                Rating = Str(s, "rating"),
                Added = long.TryParse(Str(s, "added"), out var added) ? added : 0,
                Group = CatName(cats, Str(s, "category_id")),
                Url = MovieUrl(id, ext)
            });
        }
        return list;
    }

    public async Task<List<SeriesEntry>> GetSeriesAsync(CancellationToken ct = default)
    {
        var cats = await GetCategoriesAsync("get_series_categories", ct).ConfigureAwait(false);
        var root = await GetJsonAsync(ApiUrl("get_series"), ct).ConfigureAwait(false);
        var list = new List<SeriesEntry>();
        if (root.ValueKind != JsonValueKind.Array) return list;
        foreach (var s in root.EnumerateArray())
        {
            var id = Str(s, "series_id"); if (id == null) continue;
            var name = Str(s, "name") ?? id;
            var entry = new SeriesEntry
            {
                Id = id,
                Name = name,
                Cover = Str(s, "cover"),
                Plot = Str(s, "plot"),
                Rating = Str(s, "rating"),
                Added = long.TryParse(Str(s, "last_modified"), out var lm) ? lm : 0,
                Group = CatName(cats, Str(s, "category_id")),
            };
            entry.EpisodeLoader = c => GetSeriesEpisodesAsync(id, name, entry.Group, c);
            list.Add(entry);
        }
        return list;
    }

    public async Task<List<MediaItem>> GetSeriesEpisodesAsync(string seriesId, string seriesName, string group = "", CancellationToken ct = default)
    {
        var root = await GetJsonAsync(ApiUrl("get_series_info", "series_id=" + Uri.EscapeDataString(seriesId)), ct).ConfigureAwait(false);
        var list = new List<MediaItem>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("episodes", out var eps)) return list;

        IEnumerable<(string? seasonKey, JsonElement ep)> Flatten()
        {
            if (eps.ValueKind == JsonValueKind.Object)
            {
                foreach (var season in eps.EnumerateObject())
                    if (season.Value.ValueKind == JsonValueKind.Array)
                        foreach (var e in season.Value.EnumerateArray()) yield return (season.Name, e);
            }
            else if (eps.ValueKind == JsonValueKind.Array)
            {
                foreach (var season in eps.EnumerateArray())
                {
                    if (season.ValueKind == JsonValueKind.Array)
                        foreach (var e in season.EnumerateArray()) yield return (null, e);
                    else if (season.ValueKind == JsonValueKind.Object) yield return (null, season);
                }
            }
        }

        foreach (var (seasonKey, e) in Flatten())
        {
            var id = Str(e, "id"); if (id == null) continue;
            int.TryParse(Str(e, "season") ?? seasonKey, out var season);
            int.TryParse(Str(e, "episode_num"), out var epNum);
            var ext = Str(e, "container_extension") ?? "mp4";
            var title = Str(e, "title");
            var label = $"S{season:00}E{epNum:00}";
            list.Add(new MediaItem
            {
                Id = id,
                Kind = MediaKind.Episode,
                SeriesName = seriesName,
                Season = season,
                Episode = epNum,
                Group = group,
                Title = string.IsNullOrWhiteSpace(title) ? $"{seriesName} {label}" : (title!.Contains(label, StringComparison.OrdinalIgnoreCase) ? title! : $"{label} - {title}"),
                Url = SeriesUrl(id, ext)
            });
        }
        return list.OrderBy(x => x.Season).ThenBy(x => x.Episode).ToList();
    }

    public async Task<Library> LoadLibraryAsync(CancellationToken ct = default)
    {
        var acc = await AuthenticateAsync(ct).ConfigureAwait(false);
        var liveT = GetLiveStreamsAsync(ct);
        var vodT = GetMoviesAsync(ct);
        var serT = GetSeriesAsync(ct);
        await Task.WhenAll(liveT, vodT, serT).ConfigureAwait(false);
        var lib = new Library
        {
            SourceDescription = $"Xtream: {BaseUrl}",
            AccountInfo = $"Durum: {acc.Status} | Bitiş: {(acc.ExpiresAt?.LocalDateTime.ToString("dd.MM.yyyy") ?? "sınırsız")} | Bağlantı: {acc.ActiveConnections}/{acc.MaxConnections}"
        };
        lib.Live.AddRange(liveT.Result);
        lib.Movies.AddRange(vodT.Result);
        lib.Series.AddRange(serT.Result);
        return lib;
    }

    private string Cred => $"{Uri.EscapeDataString(Username)}/{Uri.EscapeDataString(Password)}";
    public string LiveUrl(string streamId) => $"{BaseUrl}/live/{Cred}/{streamId}.{LiveExtension}";
    public string MovieUrl(string streamId, string ext) => $"{BaseUrl}/movie/{Cred}/{streamId}.{ext}";
    public string SeriesUrl(string episodeId, string ext) => $"{BaseUrl}/series/{Cred}/{episodeId}.{ext}";

    private static string CatName(Dictionary<string, string> cats, string? id)
        => id != null && cats.TryGetValue(id, out var n) ? n : "Diğer";

    /// <summary>Paneller sayıları bazen string bazen number döndürür; ikisini de string'e çevirir.</summary>
    internal static string? Str(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : v.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => null
        };
    }
}
