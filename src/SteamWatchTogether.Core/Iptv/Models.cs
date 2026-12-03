namespace SteamWatchTogether.Iptv;

public enum MediaKind { Live, Movie, Episode }

/// <summary>Oynatılabilir tek bir öğe (kanal, film ya da bölüm).</summary>
public sealed class MediaItem
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Group { get; set; } = "";
    public string? Logo { get; set; }
    public MediaKind Kind { get; set; }
    public string? Id { get; set; }
    public string? TvgId { get; set; }
    public string? Rating { get; set; }
    public long Added { get; set; }
    /// <summary>VLC seçenekleri (ör. ":http-user-agent=...").</summary>
    public List<string> Options { get; set; } = new();
    // Bölümler için
    public string? SeriesName { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }

    public bool IsLive => Kind == MediaKind.Live;
    public override string ToString() => Title;
}

/// <summary>Bir dizi; bölümleri tembel yüklenebilir (Xtream get_series_info).</summary>
public sealed class SeriesEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string? Cover { get; set; }
    public string? Plot { get; set; }
    public string? Rating { get; set; }
    public long Added { get; set; }
    public List<MediaItem>? Episodes { get; set; }
    public Func<CancellationToken, Task<List<MediaItem>>>? EpisodeLoader { get; set; }

    public async Task<List<MediaItem>> GetEpisodesAsync(CancellationToken ct = default)
    {
        if (Episodes != null) return Episodes;
        if (EpisodeLoader == null) return Episodes = new List<MediaItem>();
        var eps = await EpisodeLoader(ct).ConfigureAwait(false);
        Episodes = eps.OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList();
        return Episodes;
    }

    public override string ToString() => Name;
}

public sealed class Library
{
    public List<MediaItem> Live { get; } = new();
    public List<MediaItem> Movies { get; } = new();
    public List<SeriesEntry> Series { get; } = new();
    public string SourceDescription { get; set; } = "";
    public string? AccountInfo { get; set; }

    public int TotalCount => Live.Count + Movies.Count + Series.Count;
}
