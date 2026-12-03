using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text;
using System.Text.Json;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Tests.Infra;

namespace SteamWatchTogether.Tests;

/// <summary>Zengin bir M3U kataloğuyla (yerel afişler) tüm ekranları gezip ekran görüntüsü alır.</summary>
public partial class AppE2ETests
{
    private string MakeGalleryCatalog()
    {
        var dir = Path.Combine(Path.GetTempPath(), "swt_gallery");
        Directory.CreateDirectory(dir);
        string Poster(string name, Color a, Color b, int w = 300, int h = 450)
        {
            var path = Path.Combine(dir, $"{Math.Abs(name.GetHashCode()):x}_{w}.png");
            if (File.Exists(path)) return path;
            using var bmp = new Bitmap(w, h);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAlias;
            using (var br = new LinearGradientBrush(new Rectangle(0, 0, w, h), a, b, 65f)) g.FillRectangle(br, 0, 0, w, h);
            using (var circle = new SolidBrush(Color.FromArgb(60, Color.White))) g.FillEllipse(circle, w / 5, h / 6, w * 3 / 5, w * 3 / 5);
            using var f = new Font("Segoe UI", w / 9f, FontStyle.Bold);
            var rect = new RectangleF(16, h * 0.58f, w - 32, h * 0.4f);
            g.DrawString(name.ToUpperInvariant(), f, Brushes.White, rect, new StringFormat { Alignment = StringAlignment.Center });
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return path;
        }
        var palette = new[] { (Color.FromArgb(20, 30, 90), Color.FromArgb(190, 30, 60)), (Color.FromArgb(10, 60, 50), Color.FromArgb(230, 160, 40)), (Color.FromArgb(60, 10, 80), Color.FromArgb(20, 150, 200)), (Color.FromArgb(80, 20, 10), Color.FromArgb(240, 90, 30)), (Color.FromArgb(15, 15, 15), Color.FromArgb(120, 120, 130)) };
        var sb = new StringBuilder("#EXTM3U\n");
        var movieUrl = $"{_srv.BaseUrl}/movie/demo/p%40ss%20word/201.avi";
        var groups = new[] { "Aksiyon", "Komedi", "Bilim Kurgu", "Dram" };
        var names = new[] { "Gece Yarısı", "Son Kale", "Kızıl Nehir", "Sessiz Dağ", "Yıldız Tozu", "Ayna", "Dönüş", "Rüzgar", "Kayıp Şehir", "Sınır", "Sis", "Atlas", "Yankı", "Pusula", "Mavi Saat", "Kuzey" };
        int i = 0;
        foreach (var g in groups)
            foreach (var n in names.Take(10))
            {
                var (a, b) = palette[i++ % palette.Length];
                var title = i % 3 == 0 ? $"{n} {i}" : n + (g == "Komedi" ? " 2" : "");
                sb.Append($"#EXTINF:-1 tvg-logo=\"{Poster(title, a, b)}\" group-title=\"{g}\",{title}\n{movieUrl}?{i}\n");
            }
        var seriesNames = new[] { "Kara Orman", "Mahalle", "Limandaki Ev", "Kod Adı: Atlas" };
        foreach (var s in seriesNames)
        {
            var (a, b) = palette[i++ % palette.Length];
            var cover = Poster(s, a, b);
            for (int season = 1; season <= 2; season++)
                for (int e = 1; e <= 5; e++)
                    sb.Append($"#EXTINF:-1 tvg-logo=\"{cover}\" group-title=\"Yerli Diziler\",{s} S{season:00}E{e:00}\n{_srv.BaseUrl}/series/demo/p%40ss%20word/30{e}.avi?{s.GetHashCode()}{season}\n");
        }
        var channels = new[] { "TRT 1 HD", "Show TV", "Star TV", "ATV", "Kanal D", "TV8", "NOW", "TRT Spor", "beIN Sports 1", "NTV", "Habertürk", "CNN Türk", "TRT Belgesel", "Cartoon Network" };
        foreach (var c in channels)
        {
            var (a, b) = palette[i++ % palette.Length];
            sb.Append($"#EXTINF:-1 tvg-logo=\"{Poster(c, a, b, 320, 180)}\" group-title=\"{(c.Contains("Spor") || c.Contains("beIN") ? "Spor" : c.Contains("Haber") || c.Contains("NTV") || c.Contains("CNN") ? "Haber" : "Ulusal")}\",{c}\n{_srv.BaseUrl}/live/demo/p%40ss%20word/10{i % 3 + 1}.ts\n");
        }
        var m3u = Path.Combine(dir, "galeri.m3u");
        File.WriteAllText(m3u, sb.ToString());
        var path = Path.Combine(Path.GetTempPath(), $"swt_e2e_{Guid.NewGuid():N}.json");
        _tempFiles.Add(path);
        var st = new AppSettings { LastProfile = "Ev", Volume = 0 };
        st.Profiles.Add(new IptvProfile { Name = "Ev", Type = ProfileType.M3u, M3uSource = m3u });
        new ProfileStore(path).Save(st);
        return path;
    }

    [Fact]
    public async Task Ui_gallery_all_screens()
    {
        var settings = MakeGalleryCatalog();
        using var a = new AppInstance($"--no-steam --name Deniz --settings \"{settings}\"");
        await a.ConnectAsync();
        var s = await WaitState(a, s => s.GetProperty("library").ValueKind == JsonValueKind.Object, "kütüphane");
        Assert.Equal(40, s.GetProperty("library").GetProperty("movies").GetInt32());
        Assert.Equal(4, s.GetProperty("library").GetProperty("series").GetInt32());
        await a.Cmd("page home"); await Task.Delay(1500);
        await Shot(a, "7_ana_sayfa.png");
        await a.Cmd("party 0"); await a.Cmd("page movies"); await Task.Delay(1500);
        await Shot(a, "8_filmler.png");
        await a.Cmd("page live"); await Task.Delay(1200);
        await Shot(a, "9_canli_tv.png");
        await a.Cmd("page series"); await Task.Delay(1200);
        await Shot(a, "10_diziler.png");
        await a.Cmd("detail series 0"); await Task.Delay(1500);
        await Shot(a, "11_dizi_detay.png");
        await a.Cmd("party 1");
        await a.Cmd("detail movie 3"); await Task.Delay(1200);
        await Shot(a, "12_film_detay.png");
        await a.Cmd("playlib movie 0");
        await WaitState(a, s => PStatus(s) == "Playing" && PPos(s) > 1000, "oynatma");
        s = await a.State();
        Assert.True(s.GetProperty("ui").GetProperty("playerVisible").GetBoolean(), "oynatıcı açılmadı");
        Assert.True(s.GetProperty("ui").GetProperty("framesShown").GetInt64() > 0, "video karesi çizilmedi");
        await Shot(a, "13_oynatici.png");
        await a.Cmd("pause"); await Task.Delay(800);
        await a.Cmd("browse"); await a.Cmd("page home"); await Task.Delay(1200);
        await Shot(a, "14_mini_oynatici.png");
        await a.Cmd("quit");
        a.Proc.WaitForExit(10000);
        Assert.Equal(0, a.Proc.ExitCode);
    }
}
