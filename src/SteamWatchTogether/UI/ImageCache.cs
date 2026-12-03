using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace SteamWatchTogether.UI;

/// <summary>Afiş/logo görsellerini arka planda indirip küçültülmüş olarak bellekte tutar (en fazla 6 eşzamanlı indirme).</summary>
internal static class ImageCache
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly SemaphoreSlim Gate = new(6);
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new();
    private static readonly ConcurrentQueue<string> Order = new();
    private const int MaxEntries = 1500;

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, ConnectTimeout = TimeSpan.FromSeconds(8) })
        { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        return h;
    }

    public static bool TryGetLoaded(string? url, out Bitmap? bmp)
    {
        bmp = null;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (Cache.TryGetValue(Key(url, 0), out var t) && t.IsCompletedSuccessfully) { bmp = t.Result; return true; }
        return false;
    }

    private static string Key(string url, int w) => url;

    /// <summary>Görseli yükler; tamamlanınca UI iş parçacığında <paramref name="apply"/> çağrılır.</summary>
    public static void Load(string? url, int decodeWidth, Action<Bitmap> apply)
    {
        if (string.IsNullOrWhiteSpace(url) || !(url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || File.Exists(url))) return;
        var task = Cache.GetOrAdd(Key(url, decodeWidth), u => { Order.Enqueue(u); Trim(); return Fetch(url, decodeWidth); });
        if (task.IsCompletedSuccessfully) { if (task.Result != null) apply(task.Result); return; }
        task.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result != null) Dispatcher.UIThread.Post(() => apply(t.Result));
        }, TaskScheduler.Default);
    }

    private static async Task<Bitmap?> Fetch(string url, int width)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            byte[] data = File.Exists(url) ? await File.ReadAllBytesAsync(url).ConfigureAwait(false) : await Http.GetByteArrayAsync(url).ConfigureAwait(false);
            if (data.Length < 16) return null;
            using var ms = new MemoryStream(data);
            return Bitmap.DecodeToWidth(ms, width, BitmapInterpolationMode.MediumQuality);
        }
        catch { return null; }
        finally { Gate.Release(); }
    }

    private static void Trim()
    {
        while (Order.Count > MaxEntries && Order.TryDequeue(out var old)) Cache.TryRemove(old, out _);
    }
}
