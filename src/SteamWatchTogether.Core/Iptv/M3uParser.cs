using System.Text;
using System.Text.RegularExpressions;

namespace SteamWatchTogether.Iptv;

/// <summary>
/// M3U / M3U8 (EXTINF) IPTV oynatma listesi ayrıştırıcısı.
/// Desteklenenler: tvg-* öznitelikleri, group-title, #EXTGRP, #EXTVLCOPT, Kodi tarzı "url|User-Agent=..." başlıkları,
/// /movie/ ve /series/ yollarından film/dizi sınıflandırması, "S01E02" kalıbından dizi gruplama.
/// </summary>
public static partial class M3uParser
{
    [GeneratedRegex("([A-Za-z0-9_-]+)=\"([^\"]*)\"")]
    private static partial Regex AttrRegex();

    [GeneratedRegex(@"^(?<name>.*?)[\s._\-:|]*S(?<s>\d{1,3})[\s._-]*E(?<e>\d{1,4})", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeRegex();

    public static Library Parse(string content, string sourceDescription = "M3U")
    {
        var items = ParseItems(content);
        return BuildLibrary(items, sourceDescription);
    }

    public static List<MediaItem> ParseItems(string content)
    {
        var result = new List<MediaItem>();
        if (string.IsNullOrEmpty(content)) return result;
        if (content[0] == '﻿') content = content[1..];

        MediaItem? pending = null;
        string? pendingGroup = null;
        var pendingOptions = new List<string>();

        using var reader = new StringReader(content);
        string? raw;
        while ((raw = reader.ReadLine()) != null)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                pending = ParseExtInf(line);
                pendingGroup = null;
                pendingOptions = new List<string>();
                continue;
            }
            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
            {
                pendingGroup = line[8..].Trim();
                continue;
            }
            if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
            {
                pendingOptions.Add(":" + line[11..].Trim());
                continue;
            }
            if (line.StartsWith("#KODIPROP:", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith('#')) continue;

            // URL satırı
            var item = pending ?? new MediaItem { Title = GuessTitleFromUrl(line) };
            if (string.IsNullOrEmpty(item.Group) && pendingGroup != null) item.Group = pendingGroup;
            item.Options.AddRange(pendingOptions);
            var (url, opts) = SplitKodiHeaders(line);
            item.Url = url;
            item.Options.AddRange(opts);
            if (string.IsNullOrWhiteSpace(item.Title)) item.Title = GuessTitleFromUrl(url);
            Classify(item);
            result.Add(item);

            pending = null;
            pendingGroup = null;
            pendingOptions = new List<string>();
        }
        return result;
    }

    internal static MediaItem ParseExtInf(string line)
    {
        var item = new MediaItem();
        // "#EXTINF:" sonrası: süre + öznitelikler , başlık  -> tırnak dışındaki ilk virgül başlığı ayırır.
        int colon = line.IndexOf(':');
        string body = colon >= 0 ? line[(colon + 1)..] : "";
        int commaIdx = -1;
        bool inQuote = false;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c == '"') inQuote = !inQuote;
            else if (c == ',' && !inQuote) { commaIdx = i; break; }
        }
        string attrsPart = commaIdx >= 0 ? body[..commaIdx] : body;
        string title = commaIdx >= 0 ? body[(commaIdx + 1)..].Trim() : "";

        foreach (Match m in AttrRegex().Matches(attrsPart))
        {
            var key = m.Groups[1].Value.ToLowerInvariant();
            var val = m.Groups[2].Value.Trim();
            switch (key)
            {
                case "tvg-name": if (string.IsNullOrEmpty(title)) title = val; break;
                case "tvg-logo": item.Logo = val; break;
                case "tvg-id": item.TvgId = val; break;
                case "group-title": item.Group = val; break;
                case "http-user-agent": case "user-agent": item.Options.Add(":http-user-agent=" + val); break;
                case "http-referrer": case "referrer": item.Options.Add(":http-referrer=" + val); break;
            }
        }
        item.Title = title;
        return item;
    }

    /// <summary>Kodi tarzı "http://x/y.ts|User-Agent=abc&amp;Referer=def" başlıklarını VLC seçeneklerine çevirir.</summary>
    internal static (string url, List<string> options) SplitKodiHeaders(string line)
    {
        var opts = new List<string>();
        int pipe = line.IndexOf('|');
        if (pipe < 0) return (line, opts);
        string url = line[..pipe];
        foreach (var part in line[(pipe + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq].Trim().ToLowerInvariant();
            var v = Uri.UnescapeDataString(part[(eq + 1)..].Trim());
            if (k == "user-agent") opts.Add(":http-user-agent=" + v);
            else if (k is "referer" or "referrer") opts.Add(":http-referrer=" + v);
        }
        return (url, opts);
    }

    internal static void Classify(MediaItem item)
    {
        var u = item.Url.ToLowerInvariant();
        if (u.Contains("/series/")) item.Kind = MediaKind.Episode;
        else if (u.Contains("/movie/")) item.Kind = MediaKind.Movie;
        else
        {
            // Uzantı tabanlı tahmin: .mp4/.mkv/.avi gibi dosyalar VOD'dur.
            var path = u.Split('?')[0];
            if (path.EndsWith(".mp4") || path.EndsWith(".mkv") || path.EndsWith(".avi") || path.EndsWith(".mov") || path.EndsWith(".webm"))
                item.Kind = EpisodeRegex().IsMatch(item.Title) ? MediaKind.Episode : MediaKind.Movie;
            else item.Kind = MediaKind.Live;
        }

        if (item.Kind == MediaKind.Episode)
        {
            var m = EpisodeRegex().Match(item.Title);
            if (m.Success)
            {
                item.SeriesName = m.Groups["name"].Value.Trim(' ', '-', '.', '_', ':', '|');
                item.Season = int.Parse(m.Groups["s"].Value);
                item.Episode = int.Parse(m.Groups["e"].Value);
            }
            if (string.IsNullOrWhiteSpace(item.SeriesName))
                item.SeriesName = string.IsNullOrWhiteSpace(item.Group) ? item.Title : item.Group;
        }
    }

    internal static Library BuildLibrary(List<MediaItem> items, string sourceDescription)
    {
        var lib = new Library { SourceDescription = sourceDescription };
        foreach (var it in items)
        {
            if (it.Kind == MediaKind.Live) lib.Live.Add(it);
            else if (it.Kind == MediaKind.Movie) lib.Movies.Add(it);
        }
        var series = items.Where(i => i.Kind == MediaKind.Episode)
            .GroupBy(i => i.SeriesName ?? "?", StringComparer.OrdinalIgnoreCase);
        int n = 0;
        foreach (var g in series)
        {
            var eps = g.OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList();
            lib.Series.Add(new SeriesEntry
            {
                Id = "m3u-" + (n++),
                Name = g.Key,
                Group = eps[0].Group,
                Cover = eps[0].Logo,
                Episodes = eps
            });
        }
        return lib;
    }

    private static string GuessTitleFromUrl(string url)
    {
        try
        {
            var path = url.Split('?', '|')[0].TrimEnd('/');
            var last = path[(path.LastIndexOf('/') + 1)..];
            return Uri.UnescapeDataString(last);
        }
        catch { return url; }
    }

    /// <summary>Bir M3U'yu dosyadan veya URL'den okur.</summary>
    public static async Task<string> LoadTextAsync(string source, HttpClient http, CancellationToken ct = default)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
        {
            var bytes = await http.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }
        var path = source.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(source).LocalPath : source;
        return await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
    }
}
