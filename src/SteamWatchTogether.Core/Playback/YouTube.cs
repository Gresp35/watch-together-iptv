using System.Collections.Concurrent;
using YoutubeExplode;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace SteamWatchTogether.Playback;

/// <summary>YouTube bağlantısı bilgisi (başlık, süre, canlı mı).</summary>
public sealed record YouTubeInfo(string VideoId, string Url, string Title, string Author, TimeSpan? Duration, string? Thumbnail)
{
    public bool IsLive => Duration is null || Duration == TimeSpan.Zero;
}

/// <summary>Oynatılabilir akış adresleri: video (+ ayrı ses).</summary>
public sealed record YouTubeStreams(string VideoUrl, string? AudioUrl, string Quality, bool IsLive);

/// <summary>
/// YouTube bağlantılarını tanır ve oynatılabilir akışlara çevirir. Akış adresleri IP'ye bağlı ve süreli olduğundan
/// odadaki herkes bağlantıyı KENDİSİ çözer; ağda yalnızca "https://www.youtube.com/watch?v=ID" gezer.
/// </summary>
public static class YouTube
{
    private static readonly YoutubeClient Client = new();
    private static readonly ConcurrentDictionary<string, (YouTubeStreams s, DateTime at)> StreamCache = new();
    private static readonly ConcurrentDictionary<string, YouTubeInfo> InfoCache = new();

    /// <summary>Metindeki (ya da bağlantıdaki) YouTube video kimliğini bulur.</summary>
    public static bool TryGetVideoId(string? text, out string id)
    {
        id = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in text.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim().Trim('<', '>', '(', ')', '"', '\'');
            if (!LooksLikeYouTube(t)) continue;
            var parsed = VideoId.TryParse(t);
            if (parsed != null) { id = parsed.Value.Value; return true; }
        }
        return false;
    }

    private static bool LooksLikeYouTube(string t)
    {
        var l = t.ToLowerInvariant();
        return l.Contains("youtube.com/") || l.Contains("youtu.be/") || l.Contains("youtube-nocookie.com/");
    }

    public static bool IsYouTubeUrl(string? url) => url != null && LooksLikeYouTube(url) && TryGetVideoId(url, out _);

    public static string WatchUrl(string id) => "https://www.youtube.com/watch?v=" + id;

    /// <summary>Bağlantıdaki başlangıç saniyesi (t=90, t=1m30s, start=90).</summary>
    public static long StartMsFromUrl(string url)
    {
        try
        {
            var q = url.Contains('?') ? url[(url.IndexOf('?') + 1)..] : "";
            if (url.Contains('#')) q += "&" + url[(url.IndexOf('#') + 1)..];
            foreach (var part in q.Split('&'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2 || (kv[0] != "t" && kv[0] != "start")) continue;
                var v = Uri.UnescapeDataString(kv[1]).Trim().ToLowerInvariant();
                if (long.TryParse(v.TrimEnd('s'), out var secs)) return secs * 1000;
                long total = 0, num = 0;
                foreach (var ch in v)
                {
                    if (char.IsDigit(ch)) num = num * 10 + (ch - '0');
                    else { total += ch switch { 'h' => num * 3600, 'm' => num * 60, 's' => num, _ => 0 }; num = 0; }
                }
                return (total + num) * 1000;
            }
        }
        catch { }
        return 0;
    }

    public static async Task<YouTubeInfo> GetInfoAsync(string urlOrId, CancellationToken ct = default)
    {
        if (!TryGetVideoId(urlOrId, out var id))
        {
            var p = VideoId.TryParse(urlOrId);
            if (p == null) throw new FormatException("Geçerli bir YouTube bağlantısı değil.");
            id = p.Value.Value;
        }
        if (InfoCache.TryGetValue(id, out var cached)) return cached;
        var v = await Client.Videos.GetAsync(id, ct).ConfigureAwait(false);
        var thumb = v.Thumbnails.OrderByDescending(t => t.Resolution.Area).FirstOrDefault()?.Url;
        var info = new YouTubeInfo(id, WatchUrl(id), v.Title, v.Author.ChannelTitle, v.Duration, thumb);
        InfoCache[id] = info;
        return info;
    }

    /// <summary>
    /// En iyi oynatılabilir akışları seçer: ≤1080p H.264 (MP4) video + en iyi AAC ses (VLC ':input-slave' ile birleştirir).
    /// Canlı yayınlarda HLS adresi döner.
    /// </summary>
    public static async Task<YouTubeStreams> ResolveAsync(string url, CancellationToken ct = default)
    {
        if (!TryGetVideoId(url, out var id)) throw new FormatException("Geçerli bir YouTube bağlantısı değil.");
        if (StreamCache.TryGetValue(id, out var c) && DateTime.UtcNow - c.at < TimeSpan.FromHours(2)) return c.s;

        Exception? last = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var s = await ResolveOnceAsync(id, ct).ConfigureAwait(false);
                StreamCache[id] = (s, DateTime.UtcNow);
                return s;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { last = ex; await Task.Delay(700, ct).ConfigureAwait(false); }
        }
        throw new InvalidOperationException("YouTube videosu açılamadı: " + Friendly(last), last);
    }

    private static async Task<YouTubeStreams> ResolveOnceAsync(string id, CancellationToken ct)
    {
        StreamManifest? manifest = null;
        try { manifest = await Client.Videos.Streams.GetManifestAsync(id, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Canlı yayınlarda manifest gelmeyebilir: HLS adresini dene
            var hls = await Client.Videos.Streams.GetHttpLiveStreamUrlAsync(id, ct).ConfigureAwait(false);
            return new YouTubeStreams(hls, null, "Canlı", true);
        }

        var videos = manifest.GetVideoOnlyStreams().ToList();
        var audios = manifest.GetAudioOnlyStreams().ToList();
        var muxed = manifest.GetMuxedStreams().ToList();

        var video = videos
            .Where(v => v.VideoQuality.MaxHeight <= 1080)
            .OrderBy(v => v.Container == Container.Mp4 && v.VideoCodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ? 0
                       : v.Container == Container.WebM ? 1 : 2)
            .ThenByDescending(v => v.VideoQuality.MaxHeight)
            .ThenByDescending(v => v.VideoQuality.Framerate)
            .FirstOrDefault();
        // H.264 varsa onu tercih et ama çözünürlüğü daha düşük olsa bile (her Mac/PC donanımda çözer)
        var avc = videos.Where(v => v.Container == Container.Mp4 && v.VideoCodec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) && v.VideoQuality.MaxHeight <= 1080)
                        .OrderByDescending(v => v.VideoQuality.MaxHeight).ThenByDescending(v => v.VideoQuality.Framerate).FirstOrDefault();
        if (avc != null) video = avc;

        var audio = audios
            .OrderBy(a => a.Container == Container.Mp4 ? 0 : 1)
            .ThenByDescending(a => a.Bitrate.BitsPerSecond)
            .FirstOrDefault();

        if (video != null && audio != null)
            return new YouTubeStreams(video.Url, audio.Url, video.VideoQuality.Label, false);

        var mux = muxed.OrderByDescending(m => m.VideoQuality.MaxHeight).FirstOrDefault();
        if (mux != null) return new YouTubeStreams(mux.Url, null, mux.VideoQuality.Label, false);
        if (video != null) return new YouTubeStreams(video.Url, null, video.VideoQuality.Label, false);

        var hlsUrl = await Client.Videos.Streams.GetHttpLiveStreamUrlAsync(id, ct).ConfigureAwait(false);
        return new YouTubeStreams(hlsUrl, null, "Canlı", true);
    }

    public static void Invalidate(string url)
    {
        if (TryGetVideoId(url, out var id)) StreamCache.TryRemove(id, out _);
    }

    private static string Friendly(Exception? ex)
    {
        var m = ex?.Message ?? "bilinmeyen hata";
        var l = m.ToLowerInvariant();
        if (l.Contains("age") && l.Contains("restrict")) return "video yaş kısıtlamalı (giriş gerektiriyor).";
        if (l.Contains("private")) return "video gizli.";
        if (l.Contains("unavailable") || l.Contains("not available")) return "video kullanılamıyor (kaldırılmış ya da bölgede engelli).";
        if (l.Contains("members")) return "video yalnızca kanal üyelerine açık.";
        return m.Length > 160 ? m[..160] + "…" : m;
    }
}
