using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamWatchTogether.Iptv;

public enum ProfileType { Xtream, M3u }

public sealed class IptvProfile
{
    public string Name { get; set; } = "Yeni Profil";
    public ProfileType Type { get; set; } = ProfileType.Xtream;
    public string Server { get; set; } = "";
    public string Username { get; set; } = "";
    /// <summary>Bellekteki düz şifre; diske DPAPI ile şifreli yazılır.</summary>
    [JsonIgnore] public string Password { get; set; } = "";
    public string? PasswordProtected { get; set; }
    /// <summary>M3U için URL veya yerel dosya yolu.</summary>
    public string M3uSource { get; set; } = "";
    public string LiveExtension { get; set; } = "ts";

    public override string ToString() => $"{Name} ({(Type == ProfileType.Xtream ? "Xtream" : "M3U")})";
}

public sealed class AppSettings
{
    public List<IptvProfile> Profiles { get; set; } = new();
    public string? LastProfile { get; set; }
    public int Volume { get; set; } = 80;
    public bool AutoNextEpisode { get; set; } = true;
    public string? LanLastAddress { get; set; }
    public string? DisplayName { get; set; }
    /// <summary>Seçili mikrofon / hoparlör (OpenAL adı; null = sistem varsayılanı) ve kamera anahtarı.</summary>
    public string? MicDevice { get; set; }
    public string? SpeakerDevice { get; set; }
    public string? CameraKey { get; set; }
    /// <summary>Açık mikrofonda konuşma eşiği (0..1 RMS).</summary>
    public float VoiceThreshold { get; set; } = 0.008f;
}

/// <summary>Profilleri %APPDATA%\SteamWatchTogether\settings.json içinde saklar; şifreler Windows DPAPI ile korunur.</summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SteamWatchTogether.v1");
    public string FilePath { get; }

    public ProfileStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(DataDir, "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts) ?? new AppSettings();
            foreach (var p in s.Profiles) p.Password = Unprotect(p.PasswordProtected);
            return s;
        }
        catch
        {
            // Bozuk dosya: yedekle ve temiz başla
            try { File.Copy(FilePath, FilePath + ".bak", true); } catch { }
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        foreach (var p in settings.Profiles) p.PasswordProtected = Protect(p.Password);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOpts));
        File.Move(tmp, FilePath, true);
    }

    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SteamWatchTogether");

    // Windows: DPAPI (kullanıcı hesabına bağlı). macOS/Linux: AES-GCM + yalnızca kullanıcının okuyabildiği anahtar dosyası.
    internal static string? Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var bytes = Encoding.UTF8.GetBytes(plain);
        if (OperatingSystem.IsWindows())
            return Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
        var key = GetOrCreateKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[bytes.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, bytes, cipher, tag, Entropy);
        return "g1:" + Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    internal static string Unprotect(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return "";
        try
        {
            if (b64.StartsWith("g1:"))
            {
                var all = Convert.FromBase64String(b64[3..]);
                var plain = new byte[all.Length - 28];
                using var aes = new AesGcm(GetOrCreateKey(), 16);
                aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), plain, Entropy);
                return Encoding.UTF8.GetString(plain);
            }
            if (!OperatingSystem.IsWindows()) return "";
            var data = ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch { return ""; }
    }

    private static byte[] GetOrCreateKey()
    {
        var path = Path.Combine(DataDir, ".key");
        if (File.Exists(path)) { var k = File.ReadAllBytes(path); if (k.Length == 32) return k; }
        Directory.CreateDirectory(DataDir);
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return key;
    }
}

public static class LibraryLoader
{
    public static HttpClient CreateHttpClient()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        })
        { Timeout = TimeSpan.FromSeconds(90) };
        // Birçok IPTV paneli bilinmeyen istemcileri reddeder; oynatıcı ile aynı kimliği kullanıyoruz.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VLC/3.0.24 LibVLC/3.0.24");
        return http;
    }

    public static async Task<Library> LoadAsync(IptvProfile profile, HttpClient http, CancellationToken ct = default)
    {
        if (profile.Type == ProfileType.Xtream)
        {
            var xc = new XtreamClient(profile.Server, profile.Username, profile.Password, http) { LiveExtension = profile.LiveExtension };
            return await xc.LoadLibraryAsync(ct).ConfigureAwait(false);
        }
        var text = await M3uParser.LoadTextAsync(profile.M3uSource, http, ct).ConfigureAwait(false);
        if (!text.TrimStart('﻿', ' ', '\r', '\n').StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) && !text.Contains("#EXTINF", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Bu dosya/adres geçerli bir M3U listesi değil.");
        return M3uParser.Parse(text, "M3U: " + profile.M3uSource);
    }
}
