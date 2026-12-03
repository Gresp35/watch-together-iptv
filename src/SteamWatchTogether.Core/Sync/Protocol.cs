using System.Text.Json;
using System.Text.Json.Serialization;
using SteamWatchTogether.Iptv;

namespace SteamWatchTogether.Sync;

/// <summary>Oturumda paylaşılan medya referansı (URL'yi herkes aynı IPTV'den oynatır).</summary>
public sealed class MediaRef
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public MediaKind Kind { get; set; }
    public List<string>? Options { get; set; }
    public string? SeriesName { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }

    [JsonIgnore] public bool IsLive => Kind == MediaKind.Live;

    public static MediaRef From(MediaItem m) => new()
    {
        Url = m.Url, Title = m.Title, Kind = m.Kind,
        Options = m.Options.Count > 0 ? new List<string>(m.Options) : null,
        SeriesName = m.SeriesName, Season = m.Season, Episode = m.Episode
    };
}

public sealed class PlaybackState
{
    /// <summary>Durumu yayınlayan otorite (lobi sahibi) kimliği.</summary>
    public string Authority { get; set; } = "";
    public long Seq { get; set; }
    public MediaRef? Media { get; set; }
    public bool Playing { get; set; }
    public bool Stopped { get; set; } = true;
    public long PositionMs { get; set; }
    public long LengthMs { get; set; }
    public bool HostOnly { get; set; }
    public int QueueIndex { get; set; } = -1;
    public int QueueCount { get; set; }
    public string? NextTitle { get; set; }
    /// <summary>Son işlemi yapan kişi + işlem (UI'da "Ali durdurdu" göstermek için).</summary>
    public string? LastActionBy { get; set; }
    public string? LastAction { get; set; }

    public PlaybackState Clone() => (PlaybackState)MemberwiseClone();
}

public enum MsgType { Request, State, Queue, Chat }

public static class Cmd
{
    public const string Load = "load", Play = "play", Pause = "pause", Seek = "seek", Stop = "stop",
        Next = "next", Prev = "prev", HostOnly = "hostonly", QueueJump = "jump";
}

public sealed class SyncMessage
{
    public MsgType T { get; set; }
    public string? Cmd { get; set; }
    public MediaRef? Media { get; set; }
    public List<MediaRef>? Queue { get; set; }
    public int Index { get; set; }
    public long Pos { get; set; }
    public bool Flag { get; set; }
    public PlaybackState? State { get; set; }
    public string? Text { get; set; }

    public const string Prefix = "SWT1";
    private static readonly JsonSerializerOptions Opts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
        // Varsayılan kodlayıcı ASCII dışını \uXXXX'e çevirir => karakter sayısı == bayt sayısı (parçalama için önemli)
    };

    public string Serialize() => Prefix + JsonSerializer.Serialize(this, Opts);

    public static SyncMessage? TryParse(string payload)
    {
        if (payload == null || !payload.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<SyncMessage>(payload.AsSpan(Prefix.Length), Opts); }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Steam lobi sohbet mesajları ~4 KB ile sınırlıdır. Büyük mesajları (ör. 300 bölümlük kuyruk) parçalara böler ve
/// alıcı tarafta birleştirir. Parça biçimi: "SWTF|{msgId}|{idx}|{count}|{chunk}"
/// </summary>
public sealed class MessageFragmenter
{
    public const string FragPrefix = "SWTF|";
    public int MaxChunk { get; }
    private long _nextId;
    private readonly Dictionary<string, (string[] parts, int received, DateTime started)> _pending = new();
    private readonly object _gate = new();

    public MessageFragmenter(int maxChunk = 3500) { MaxChunk = maxChunk; _nextId = Random.Shared.Next(1, 1_000_000); }

    public IEnumerable<string> Split(string payload)
    {
        if (payload.Length <= MaxChunk) { yield return payload; yield break; }
        long id = Interlocked.Increment(ref _nextId);
        int count = (payload.Length + MaxChunk - 1) / MaxChunk;
        for (int i = 0; i < count; i++)
        {
            int start = i * MaxChunk;
            yield return $"{FragPrefix}{id}|{i}|{count}|{payload.Substring(start, Math.Min(MaxChunk, payload.Length - start))}";
        }
    }

    /// <summary>Tam bir mesaj oluştuysa döndürür; parça bekleniyorsa null.</summary>
    public string? Accept(string senderId, string data)
    {
        if (!data.StartsWith(FragPrefix, StringComparison.Ordinal)) return data;
        var p = data.Split('|', 5);
        if (p.Length != 5 || !int.TryParse(p[2], out var idx) || !int.TryParse(p[3], out var count) || count <= 0 || count > 1000 || idx < 0 || idx >= count)
            return null;
        var key = senderId + ":" + p[1];
        lock (_gate)
        {
            // Eski yarım mesajları temizle
            foreach (var k in _pending.Where(kv => (DateTime.UtcNow - kv.Value.started).TotalSeconds > 30).Select(kv => kv.Key).ToList())
                _pending.Remove(k);
            if (!_pending.TryGetValue(key, out var entry)) entry = (new string[count], 0, DateTime.UtcNow);
            if (entry.parts.Length != count) return null;
            if (entry.parts[idx] == null) { entry.parts[idx] = p[4]; entry.received++; }
            if (entry.received == count)
            {
                _pending.Remove(key);
                return string.Concat(entry.parts);
            }
            _pending[key] = entry;
            return null;
        }
    }
}
