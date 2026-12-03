using SteamWatchTogether.Iptv;
using SteamWatchTogether.Tests.Infra;

namespace SteamWatchTogether.Tests;

public class M3uParserTests
{
    [Fact]
    public void Parses_attributes_title_with_comma_and_groups()
    {
        var text = "#EXTM3U\r\n#EXTINF:-1 tvg-id=\"a.tr\" tvg-name=\"A, B\" tvg-logo=\"http://l/a.png\" group-title=\"Haber\",Kanal A, Canlı\r\nhttp://h/live/u/p/1.ts\r\n";
        var items = M3uParser.ParseItems(text);
        var i = Assert.Single(items);
        Assert.Equal("Kanal A, Canlı", i.Title);
        Assert.Equal("Haber", i.Group);
        Assert.Equal("a.tr", i.TvgId);
        Assert.Equal("http://l/a.png", i.Logo);
        Assert.Equal(MediaKind.Live, i.Kind);
        Assert.Equal("http://h/live/u/p/1.ts", i.Url);
    }

    [Fact]
    public void Handles_bom_missing_title_extgrp_vlcopt_and_kodi_headers()
    {
        var text = "\uFEFF#EXTM3U\n#EXTINF:-1 tvg-name=\"Yedek İsim\",\n#EXTGRP:Belgesel\n#EXTVLCOPT:http-user-agent=MyUA\nhttp://h/x.m3u8|User-Agent=Kodi%2F1&Referer=http://r/\n\n#EXTINF:0,Başlıksız grup\nhttp://h/y.ts\nhttp://h/plain/z.ts\n";
        var items = M3uParser.ParseItems(text);
        Assert.Equal(3, items.Count);
        Assert.Equal("Yedek İsim", items[0].Title);
        Assert.Equal("Belgesel", items[0].Group);
        Assert.Equal("http://h/x.m3u8", items[0].Url);
        Assert.Contains(":http-user-agent=MyUA", items[0].Options);
        Assert.Contains(":http-user-agent=Kodi/1", items[0].Options);
        Assert.Contains(":http-referrer=http://r/", items[0].Options);
        Assert.Equal("Başlıksız grup", items[1].Title);
        Assert.Equal("z.ts", items[2].Title); // EXTINF olmadan çıplak URL
    }

    [Fact]
    public void Classifies_movies_series_and_groups_episodes_in_order()
    {
        var text = """
            #EXTM3U
            #EXTINF:-1 group-title="Film",Matrix (1999)
            http://h/movie/u/p/10.mkv
            #EXTINF:-1 group-title="Dizi",Kurtlar Vadisi S02 E05
            http://h/series/u/p/22.mp4
            #EXTINF:-1 group-title="Dizi",Kurtlar Vadisi S01 E10
            http://h/series/u/p/21.mp4
            #EXTINF:-1 group-title="Dizi",Kurtlar Vadisi S01E02
            http://h/series/u/p/20.mp4
            #EXTINF:-1 group-title="Dizi",Başka.Dizi.S1.E1
            http://h/series/u/p/30.mp4
            #EXTINF:-1,Dosya film
            http://h/files/video.mp4?token=1
            """;
        var lib = M3uParser.Parse(text);
        Assert.Equal(2, lib.Movies.Count);
        Assert.Empty(lib.Live);
        Assert.Equal(2, lib.Series.Count);
        var kv = lib.Series.Single(s => s.Name == "Kurtlar Vadisi");
        Assert.Equal(new[] { "20", "21", "22" }, kv.Episodes!.Select(e => Path.GetFileNameWithoutExtension(e.Url)));
        Assert.Equal((1, 2), (kv.Episodes![0].Season, kv.Episodes[0].Episode));
        Assert.Equal((2, 5), (kv.Episodes![2].Season, kv.Episodes[2].Episode));
        Assert.Contains(lib.Series, s => s.Name == "Başka.Dizi" || s.Name == "Başka Dizi" || s.Name.StartsWith("Başka"));
    }

    [Fact]
    public void Empty_and_garbage_input_do_not_throw()
    {
        Assert.Empty(M3uParser.ParseItems(""));
        Assert.Empty(M3uParser.ParseItems("#EXTM3U\n#EXTINF:-1,Yalnız başlık\n"));
        var lib = M3uParser.Parse("rastgele metin olmayan\n");
        Assert.Single(lib.Live);
    }

    [Fact]
    public void Large_playlist_parses_fast()
    {
        var sb = new System.Text.StringBuilder("#EXTM3U\n");
        for (int i = 0; i < 60_000; i++) sb.Append($"#EXTINF:-1 tvg-id=\"c{i}\" group-title=\"G{i % 40}\",Kanal {i}\nhttp://h/live/u/p/{i}.ts\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lib = M3uParser.Parse(sb.ToString());
        sw.Stop();
        Assert.Equal(60_000, lib.Live.Count);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Çok yavaş: {sw.ElapsedMilliseconds} ms");
    }
}

public class XtreamClientTests : IDisposable
{
    private readonly FakeIptvServer _srv = new();
    private readonly HttpClient _http = LibraryLoader.CreateHttpClient();
    public void Dispose() { _srv.Dispose(); _http.Dispose(); }

    [Fact]
    public void NormalizeServer_accepts_various_inputs()
    {
        Assert.Equal("http://host:8080", XtreamClient.NormalizeServer("host:8080"));
        Assert.Equal("http://host:8080", XtreamClient.NormalizeServer(" http://host:8080/player_api.php?x=1 "));
        Assert.Equal("https://h.com", XtreamClient.NormalizeServer("https://h.com/"));
        Assert.Throws<XtreamException>(() => XtreamClient.NormalizeServer(""));
    }

    [Fact]
    public void Detects_xtream_credentials_in_m3u_url()
    {
        Assert.True(XtreamClient.TryParseFromM3uUrl("http://abc.tv:2095/get.php?username=ali&password=x%20y&type=m3u_plus&output=ts", out var s, out var u, out var p));
        Assert.Equal(("http://abc.tv:2095", "ali", "x y"), (s, u, p));
        Assert.False(XtreamClient.TryParseFromM3uUrl("http://abc.tv/list.m3u", out _, out _, out _));
    }

    [Fact]
    public async Task Loads_full_library_with_categories_and_urls()
    {
        var xc = new XtreamClient(_srv.BaseUrl, FakeIptvServer.User, FakeIptvServer.Pass, _http);
        var lib = await xc.LoadLibraryAsync();
        Assert.Equal(3, lib.Live.Count);
        Assert.Equal(2, lib.Movies.Count);
        Assert.Single(lib.Series);
        Assert.Contains("Active", lib.AccountInfo);
        var trt = lib.Live.Single(l => l.Title == "TRT 1 HD");
        Assert.Equal("Ulusal", trt.Group);
        Assert.Equal($"{_srv.BaseUrl}/live/demo/p%40ss%20word/101.ts", trt.Url);
        Assert.Equal("Spor", lib.Live.Single(l => l.Id == "102").Group);
        Assert.EndsWith("/movie/demo/p%40ss%20word/201.avi", lib.Movies[0].Url);

        // Bölümler: karışık string/sayı alanlar, sezon sıralaması
        var eps = await lib.Series[0].GetEpisodesAsync();
        Assert.Equal(new[] { "301", "302", "303" }, eps.Select(e => e.Id));
        Assert.Equal("Test Dizisi S01E01", eps[0].Title);
        Assert.Equal("S01E02 - İkinci Bölüm", eps[1].Title);
        Assert.Equal("Test Dizisi - S02E01 - Yeni Sezon", eps[2].Title);
        Assert.All(eps, e => Assert.Equal(MediaKind.Episode, e.Kind));
        Assert.EndsWith("/series/demo/p%40ss%20word/302.avi", eps[1].Url);

        // Oluşturulan URL'ler gerçekten açılabiliyor mu?
        using var resp = await _http.GetAsync(eps[0].Url, HttpCompletionOption.ResponseHeadersRead);
        Assert.True(resp.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Wrong_password_gives_clear_error()
    {
        var xc = new XtreamClient(_srv.BaseUrl, "demo", "yanlis", _http);
        var ex = await Assert.ThrowsAsync<XtreamException>(() => xc.AuthenticateAsync());
        Assert.Contains("hatalı", ex.Message);
    }

    [Fact]
    public async Task Unreachable_server_gives_clear_error()
    {
        var xc = new XtreamClient("http://127.0.0.1:1", "a", "b", _http);
        var ex = await Assert.ThrowsAsync<XtreamException>(() => xc.AuthenticateAsync());
        Assert.Contains("bağlanılamadı", ex.Message);
    }

    [Fact]
    public async Task M3u_profile_from_url_and_file_load()
    {
        var lib = await LibraryLoader.LoadAsync(new IptvProfile { Type = ProfileType.M3u, M3uSource = $"{_srv.BaseUrl}/get.php?username=demo&password=p%40ss%20word&type=m3u_plus" }, _http);
        Assert.Equal(2, lib.Live.Count);
        Assert.Single(lib.Movies);
        Assert.Single(lib.Series);
        Assert.Equal(2, lib.Series[0].Episodes!.Count);
        Assert.Equal("Spor Kanalı, Canlı", lib.Live[1].Title);

        var file = Path.Combine(Path.GetTempPath(), $"swt_{Guid.NewGuid():N}.m3u");
        await File.WriteAllTextAsync(file, _srv.M3uText());
        try
        {
            var lib2 = await LibraryLoader.LoadAsync(new IptvProfile { Type = ProfileType.M3u, M3uSource = file }, _http);
            Assert.Equal(lib.TotalCount, lib2.TotalCount);
        }
        finally { File.Delete(file); }

        await Assert.ThrowsAsync<InvalidDataException>(() => LibraryLoader.LoadAsync(new IptvProfile { Type = ProfileType.M3u, M3uSource = $"{_srv.BaseUrl}/player_api.php?username=demo&password=p%40ss%20word" }, _http));
    }

    [Fact]
    public async Task Xtream_profile_via_loader()
    {
        var lib = await LibraryLoader.LoadAsync(new IptvProfile { Type = ProfileType.Xtream, Server = $"127.0.0.1:{_srv.Port}", Username = "demo", Password = "p@ss word", LiveExtension = "m3u8" }, _http);
        Assert.All(lib.Live, l => Assert.EndsWith(".m3u8", l.Url));
    }
}

public class ProfileStoreTests
{
    [Fact]
    public void Roundtrip_encrypts_password_on_disk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swt_settings_{Guid.NewGuid():N}.json");
        try
        {
            var store = new ProfileStore(path);
            var s = new AppSettings { LastProfile = "Ev", Volume = 55 };
            s.Profiles.Add(new IptvProfile { Name = "Ev", Type = ProfileType.Xtream, Server = "http://x:80", Username = "ali", Password = "ÇokGizli!123" });
            s.Profiles.Add(new IptvProfile { Name = "Liste", Type = ProfileType.M3u, M3uSource = "C:\\a.m3u" });
            store.Save(s);

            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("ÇokGizli", raw);
            Assert.DoesNotContain("\"Password\"", raw);

            var loaded = new ProfileStore(path).Load();
            Assert.Equal(2, loaded.Profiles.Count);
            Assert.Equal("ÇokGizli!123", loaded.Profiles[0].Password);
            Assert.Equal(ProfileType.M3u, loaded.Profiles[1].Type);
            Assert.Equal(55, loaded.Volume);
            Assert.Equal("Ev", loaded.LastProfile);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Corrupt_file_yields_defaults_and_backup()
    {
        var path = Path.Combine(Path.GetTempPath(), $"swt_settings_{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{ bozuk json");
        try
        {
            var s = new ProfileStore(path).Load();
            Assert.Empty(s.Profiles);
            Assert.True(File.Exists(path + ".bak"));
        }
        finally { File.Delete(path); File.Delete(path + ".bak"); }
    }
}
