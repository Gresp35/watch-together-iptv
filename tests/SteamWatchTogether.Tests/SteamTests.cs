using System.Diagnostics;
using System.Text.Json;
using SteamWatchTogether.Sync;
using Xunit.Abstractions;

namespace SteamWatchTogether.Tests;

/// <summary>
/// Gerçek Steam testleri (Steam açık ve giriş yapılmış olmalı; değilse atlanır).
/// Not: Aynı Steam hesabı ikinci kez lobiye giremeyeceği için çok kişili senaryo LAN testleriyle,
/// Steam taşıması ise burada gerçek lobi + gerçek lobi sohbeti (kendine yankı) ile doğrulanır.
/// </summary>
[Collection("vlc")]
public class SteamTests
{
    private readonly ITestOutputHelper _out;
    public SteamTests(ITestOutputHelper o) { _out = o; }

    public static bool SteamRunning => Process.GetProcessesByName("steam").Length > 0;

    [SkippableSteamFact]
    public async Task Real_steam_lobby_roundtrip_with_fragmentation_in_app_process()
    {
        // Steam API'yi test sürecinde değil, uygulamanın kendisinde çalıştırıyoruz (gerçek kullanım).
        using var app = new AppInstance($"--name SteamTest --settings \"{Path.Combine(Path.GetTempPath(), $"swt_steam_{Guid.NewGuid():N}.json")}\"");
        await app.ConnectAsync();
        JsonElement steam = default;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20000)
        {
            steam = JsonDocument.Parse(await app.Cmd("steam")).RootElement.Clone();
            if (steam.GetProperty("initialized").GetBoolean()) break;
            await Task.Delay(500);
        }
        _out.WriteLine("steam: " + steam);
        Assert.True(steam.GetProperty("initialized").GetBoolean(), "Steam başlatılamadı: " + steam);

        var code = await app.Cmd("steamhost");
        _out.WriteLine("oda kodu: " + code);
        Assert.True(RoomCode.IsValid(code), "Kısa oda kodu alınamadı: " + code);
        var st = await app.State();
        Assert.Equal(code, st.GetProperty("code").GetString());

        // Kod, Steam'in lobi listesinde (sunucu tarafında) aranabiliyor mu? Karşı taraf tam olarak bunu yapar.
        string found = "";
        sw.Restart();
        while (sw.ElapsedMilliseconds < 20000)
        {
            found = await app.Cmd("steamfind " + code.ToLowerInvariant().Insert(3, " "));
            if (ulong.TryParse(found, out _)) break;
            await Task.Delay(1000);
        }
        _out.WriteLine("kodla bulunan lobi: " + found);
        Assert.True(ulong.TryParse(found, out var lobbyId) && lobbyId > 0, "Kodla lobi bulunamadı: " + found);
        var wrong = await app.Cmd("steamfind ZZZZZ9");
        Assert.StartsWith("ERR", wrong);
        Assert.Equal("Steam", st.GetProperty("transport").GetString());
        Assert.True(st.GetProperty("isAuthority").GetBoolean());
        Assert.Equal(1, st.GetProperty("members").GetArrayLength());

        // Lobi sohbeti Steam sunucusu üzerinden gidip geri gelir
        await app.Cmd("chat Steam üzerinden merhaba ğüşıöç");
        sw.Restart();
        while (sw.ElapsedMilliseconds < 15000)
        {
            st = await app.State();
            if (st.GetProperty("chat").EnumerateArray().Any(c => c.GetString()!.EndsWith("Steam üzerinden merhaba ğüşıöç"))) break;
            await Task.Delay(300);
        }
        Assert.Contains(st.GetProperty("chat").EnumerateArray(), c => c.GetString()!.EndsWith("Steam üzerinden merhaba ğüşıöç"));

        // Büyük kuyruk (parçalanarak) + oynatma durumu Steam lobisinde
        var urls = string.Join(";", Enumerable.Range(1, 120).Select(i => $"http://example.invalid/series/u/p/{100000 + i}.mkv"));
        await app.Cmd($"loadqueue 0|{urls}");
        st = await app.State();
        Assert.Equal(120, st.GetProperty("session").GetProperty("QueueCount").GetInt32());
        await app.Cmd("stop");
        await Task.Delay(800);
        await app.Cmd("screenshot " + Path.Combine(AppE2ETests.ArtifactDir, "4_steam_lobi.png"));
        await app.Cmd("leave");
        st = await app.State();
        Assert.Equal("Solo", st.GetProperty("transport").GetString());
    }
}

public sealed class SkippableSteamFactAttribute : FactAttribute
{
    public SkippableSteamFactAttribute()
    {
        if (!SteamTests.SteamRunning) Skip = "Steam çalışmıyor — Steam testleri atlandı.";
    }
}
