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

/// <summary>Bir ses dili (orijinal ya da dublaj).</summary>
public sealed record YouTubeAudio(string Url, string? Language, string Label, bool IsOriginal);

/// <summary>Bir YouTube altyazısı (yerel .srt dosyası).</summary>
public sealed record YouTubeCaption(string FilePath, string Language, string Label);

/// <summary>Oynatılabilir akış adresleri: video (+ ayrı ses; ilk ses parçası orijinal dildir).</summary>
public sealed record YouTubeStreams(string VideoUrl, string? AudioUrl, string Quality, bool IsLive)
{
    public IReadOnlyList<YouTubeAudio> Audios { get; init; } = Array.Empty<YouTubeAudio>();
}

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

        var langs = PickAudios(audios);
        var audio = langs.FirstOrDefault();

        if (video != null && audio != null)
            return new YouTubeStreams(video.Url, audio.Url, video.VideoQuality.Label, false) { Audios = langs };

        var mux = muxed.OrderByDescending(m => m.VideoQuality.MaxHeight).FirstOrDefault();
        if (mux != null) return new YouTubeStreams(mux.Url, null, mux.VideoQuality.Label, false);
        if (video != null) return new YouTubeStreams(video.Url, null, video.VideoQuality.Label, false);

        var hlsUrl = await Client.Videos.Streams.GetHttpLiveStreamUrlAsync(id, ct).ConfigureAwait(false);
        return new YouTubeStreams(hlsUrl, null, "Canlı", true);
    }

    /// <summary>
    /// Çok dilli (dublajlı) videolarda ses parçalarını seçer: önce orijinal dil (YouTube'un varsayılanı), sonra varsa
    /// Türkçe ve İngilizce dublaj. Her dil için en iyi MP4 (AAC) akışı. Tek dilli videolarda tek parça döner.
    /// </summary>
    internal static List<YouTubeAudio> PickAudios(IEnumerable<AudioOnlyStreamInfo> audios, int max = 3)
    {
        var all = audios.ToList();
        var pool = all.Where(a => a.Container == Container.Mp4).ToList();
        if (pool.Count == 0) pool = all;
        var groups = pool.GroupBy(a => a.AudioLanguage?.Code ?? "")
                         .Select(g => g.OrderByDescending(a => a.Bitrate.BitsPerSecond).First())
                         .ToList();
        if (groups.Count == 0) return new List<YouTubeAudio>();

        AudioOnlyStreamInfo original =
            groups.FirstOrDefault(a => a.IsAudioLanguageDefault == true)
            ?? groups.FirstOrDefault(a => (a.AudioLanguage?.Name ?? "").Contains("original", StringComparison.OrdinalIgnoreCase))
            ?? (groups.Count == 1 ? groups[0] : groups.FirstOrDefault(a => a.AudioLanguage == null))
            ?? groups.OrderByDescending(a => a.Bitrate.BitsPerSecond).First();

        var picked = new List<AudioOnlyStreamInfo> { original };
        foreach (var want in new[] { "tr", "en" })
        {
            var m = groups.FirstOrDefault(a => !picked.Contains(a) && LangIs(a.AudioLanguage?.Code, want));
            if (m != null && picked.Count < max) picked.Add(m);
        }
        return picked.Select((a, i) => new YouTubeAudio(a.Url, a.AudioLanguage?.Code,
            LanguageLabel(a.AudioLanguage?.Code, a.AudioLanguage?.Name) + (i == 0 && groups.Count > 1 ? " (orijinal)" : ""), i == 0)).ToList();
    }

    private static bool LangIs(string? code, string want) =>
        code != null && (code.Equals(want, StringComparison.OrdinalIgnoreCase) || code.StartsWith(want + "-", StringComparison.OrdinalIgnoreCase));

    internal static string LanguageLabel(string? code, string? name)
    {
        if (string.IsNullOrEmpty(code)) return "Orijinal ses";
        var c = code.Split('-')[0].ToLowerInvariant();
        string? tr = c switch
        {
            "tr" => "Türkçe", "en" => "İngilizce", "de" => "Almanca", "fr" => "Fransızca", "es" => "İspanyolca", "it" => "İtalyanca",
            "pt" => "Portekizce", "ru" => "Rusça", "ar" => "Arapça", "ja" => "Japonca", "ko" => "Korece", "zh" => "Çince",
            "hi" => "Hintçe", "nl" => "Felemenkçe", "pl" => "Lehçe", "az" => "Azerice", _ => null,
        };
        if (tr != null) return tr;
        var n = (name ?? code).Replace("original", "", StringComparison.OrdinalIgnoreCase).Trim();
        return n.Length > 0 ? n : code;
    }

    private static readonly ConcurrentDictionary<string, (IReadOnlyList<YouTubeCaption> c, DateTime at)> CaptionCache = new();

    /// <summary>
    /// YouTube altyazılarını .srt olarak indirir: Türkçe, İngilizce ve videonun kendi dili (elle yazılmış olan, yoksa otomatik).
    /// Hata olursa boş liste döner (altyazı olmadan oynatma sürer).
    /// </summary>
    public static async Task<IReadOnlyList<YouTubeCaption>> GetCaptionsAsync(string url, string? originalLanguage = null, CancellationToken ct = default)
    {
        if (!TryGetVideoId(url, out var id)) return Array.Empty<YouTubeCaption>();
        if (CaptionCache.TryGetValue(id, out var c) && DateTime.UtcNow - c.at < TimeSpan.FromHours(2) && c.c.All(x => File.Exists(x.FilePath))) return c.c;
        try
        {
            var manifest = await Client.Videos.ClosedCaptions.GetManifestAsync(id, ct).ConfigureAwait(false);
            var tracks = manifest.Tracks.ToList();
            var wanted = new List<string> { "tr", "en" };
            if (!string.IsNullOrEmpty(originalLanguage)) wanted.Add(originalLanguage.Split('-')[0]);
            var dir = Path.Combine(Path.GetTempPath(), "WatchTogether", "youtube-subs");
            Directory.CreateDirectory(dir);
            var result = new List<YouTubeCaption>();
            foreach (var lang in wanted.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var t = tracks.Where(x => LangIs(x.Language.Code, lang))
                              .OrderBy(x => x.IsAutoGenerated ? 1 : 0).FirstOrDefault();
                if (t == null) continue;
                var label = LanguageLabel(t.Language.Code, t.Language.Name) + (t.IsAutoGenerated ? " (otomatik)" : "");
                var path = Path.Combine(dir, $"{id}.{t.Language.Code}{(t.IsAutoGenerated ? ".auto" : "")}.srt");
                await Client.Videos.ClosedCaptions.DownloadAsync(t, path, null, ct).ConfigureAwait(false);
                if (new FileInfo(path).Length > 0) result.Add(new YouTubeCaption(path, t.Language.Code, label));
            }
            CaptionCache[id] = (result, DateTime.UtcNow);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch { return Array.Empty<YouTubeCaption>(); }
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
