using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.UI;

public sealed partial class MainWindow
{
    private bool _detailOpen;
    private Control? _pageBeforeDetail;
    private readonly Dictionary<NavPage, CatalogPage> _catalogs = new();

    internal Library? CurrentLibrary => _library;

    private void ShowPage(NavPage p)
    {
        _page = p;
        _detailOpen = false;
        foreach (var (k, b) in _navButtons) b.Classes.Set("active", k == p);
        if (_playerVisible) ShowBrowse();
        _pageHost.Content = p switch
        {
            NavPage.Home => BuildHome(),
            NavPage.Search => BuildSearch(_search.Text ?? ""),
            _ => GetCatalog(p),
        };
    }

    private void OnSearchChanged()
    {
        var q = (_search.Text ?? "").Trim();
        if (_page is NavPage.Live or NavPage.Movies or NavPage.Series && !_detailOpen)
        {
            GetCatalog(_page).SetQuery(q);
            return;
        }
        if (q.Length == 0) { if (_page == NavPage.Search) ShowPage(NavPage.Home); return; }
        _page = NavPage.Search;
        _detailOpen = false;
        foreach (var b in _navButtons.Values) b.Classes.Set("active", false);
        if (_playerVisible) ShowBrowse();
        _pageHost.Content = BuildSearch(q);
    }

    private CatalogPage GetCatalog(NavPage p)
    {
        if (_catalogs.TryGetValue(p, out var c)) { c.SetQuery((_search.Text ?? "").Trim()); return c; }
        c = new CatalogPage(this, p);
        _catalogs[p] = c;
        c.SetQuery((_search.Text ?? "").Trim());
        return c;
    }

    private void OnLibraryChanged()
    {
        _catalogs.Clear();
        ShowPage(_page == NavPage.Search ? NavPage.Home : _page);
    }

    // ═══════════════════════ Ana sayfa ═══════════════════════

    private Control BuildHome()
    {
        var stack = new StackPanel();
        var lib = _library;
        if (lib == null || lib.TotalCount == 0)
        {
            stack.Children.Add(BuildWelcomeHero());
            return new ScrollViewer { Content = stack };
        }

        var recentMovies = lib.Movies.OrderByDescending(m => m.Added).Take(40).ToList();
        var heroPool = recentMovies.Where(m => !string.IsNullOrEmpty(m.Logo)).Take(12).ToList();
        bool hero = true;
        if (heroPool.Count > 0) stack.Children.Add(BuildHero(heroPool[Random.Shared.Next(heroPool.Count)]));
        else if (lib.Series.FirstOrDefault(s => !string.IsNullOrEmpty(s.Cover)) is { } s0) stack.Children.Add(BuildHero(s0));
        else { stack.Children.Add(BuildWelcomeHero(loaded: true)); hero = false; }

        var rows = new StackPanel { Spacing = 26, Margin = new Thickness(0, hero ? -70 : 10, 0, 40) };
        if (recentMovies.Count > 0) rows.Children.Add(PosterRow("Son Eklenen Filmler", recentMovies.Cast<object>().ToList()));
        var recentSeries = lib.Series.OrderByDescending(s => s.Added).Take(40).Cast<object>().ToList();
        if (recentSeries.Count > 0) rows.Children.Add(PosterRow("Son Eklenen Diziler", recentSeries));
        if (lib.Live.Count > 0) rows.Children.Add(ChannelRow("Canlı Kanallar", lib.Live.Take(40).ToList()));
        foreach (var g in lib.Movies.GroupBy(m => m.Group).OrderByDescending(g => g.Count()).Take(4))
            rows.Children.Add(PosterRow(g.Key.Length > 0 ? g.Key : "Filmler", g.Take(40).Cast<object>().ToList()));
        foreach (var g in lib.Series.GroupBy(m => m.Group).OrderByDescending(g => g.Count()).Take(2))
            rows.Children.Add(PosterRow(g.Key.Length > 0 ? g.Key : "Diziler", g.Take(40).Cast<object>().ToList()));
        stack.Children.Add(rows);
        return new ScrollViewer { Content = stack };
    }

    private Control BuildWelcomeHero(bool loaded = false)
    {
        var grid = new Grid { Height = 520 };
        grid.Children.Add(new Border { Background = Skin.HGradient("#FF2A0507", "#FF141414", 0.6, "#FF160607") });
        grid.Children.Add(new Border { Background = Skin.VGradient("#00141414", "#FF141414") });
        var sp = new StackPanel { Spacing = 18, Margin = new Thickness(64, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        sp.Children.Add(new TextBlock { Text = "Birlikte izle.", FontSize = 56, FontWeight = FontWeight.Black });
        sp.Children.Add(new TextBlock { Text = "Aynı anda, aynı saniyede.", FontSize = 56, FontWeight = FontWeight.Black, Foreground = Skin.Red, Margin = new Thickness(0, -14, 0, 0) });
        sp.Children.Add(Skin.T(loaded ? "Listen yüklendi. Bir kanal, film ya da dizi seç; odadaki herkes aynı anda izlesin."
            : "IPTV listeni (Xtream Codes ya da M3U) ekle, bir oda kur ve oda kodunu paylaş. Oynat, duraklat, sar, sonraki bölüm — herkeste aynı anda olur. Sesli ve yazılı sohbet de cabası.", 17, Skin.Muted, wrap: true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 8, 0, 0) };
        if (!loaded) row.Children.Add(Skin.Btn("IPTV Ekle", OpenProfiles, "white", Skin.Icons.Plus));
        row.Children.Add(Skin.Btn(_transport is LocalTransport ? "Oda Kur / Katıl" : "Odayı Göster", () => SetPartyOpen(true), "ghost", Skin.Icons.Group));
        sp.Children.Add(row);
        grid.Children.Add(sp);
        return grid;
    }

    private static (string title, string? img, string? rating, string group, string? plot) Describe(object item) => item switch
    {
        MediaItem m => (m.Title, m.Logo, m.Rating, m.Group, null),
        SeriesEntry s => (s.Name, s.Cover, s.Rating, s.Group, s.Plot),
        _ => ("", null, null, "", null)
    };

    private static bool HasRating(string? r) => !string.IsNullOrWhiteSpace(r) && r != "0" && r != "0.0";

    private Control BuildHero(object item)
    {
        var (title, img, rating, group, plot) = Describe(item);

        var grid = new Grid { Height = 560, ClipToBounds = true };
        grid.Children.Add(new Border { Background = Skin.PlaceholderBrush(title) });
        // Dikey afişler: bulanık geniş arka plan + sağda net afiş
        var bg = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.9, Effect = new BlurEffect { Radius = 30 } };
        ImageCache.Load(img, 900, b => bg.Source = b);
        grid.Children.Add(bg);
        var poster = new Border
        {
            Width = 300, Height = 450, CornerRadius = new CornerRadius(10), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 90, 30), BoxShadow = BoxShadows.Parse("0 20 50 0 #CC000000")
        };
        var pimg = new Image { Stretch = Stretch.UniformToFill };
        ImageCache.Load(img, 400, b => pimg.Source = b);
        poster.Child = pimg;
        grid.Children.Add(poster);
        grid.Children.Add(new Border { Background = Skin.HGradient("#F2141414", "#00141414", 0.55, "#99141414") });
        grid.Children.Add(new Border { Background = Skin.VGradient("#00141414", "#FF141414"), Height = 220, VerticalAlignment = VerticalAlignment.Bottom });

        var sp = new StackPanel { Spacing = 14, Margin = new Thickness(64, 0, 0, 60), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        var tag = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        tag.Children.Add(Badge(item is MediaItem ? "FİLM" : "DİZİ"));
        tag.Children.Add(new TextBlock { Text = "Yeni eklendi", FontSize = 13, Foreground = Skin.Muted, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(tag);
        sp.Children.Add(new TextBlock { Text = title, FontSize = 52, FontWeight = FontWeight.Black, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        if (HasRating(rating)) meta.Children.Add(RatingBadge(rating!));
        if (group.Length > 0) meta.Children.Add(Skin.T(group, 15, Skin.Muted));
        sp.Children.Add(meta);
        if (!string.IsNullOrWhiteSpace(plot)) sp.Children.Add(new TextBlock { Text = plot, FontSize = 16, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 10, 0, 0) };
        if (item is MediaItem movie) row.Children.Add(Skin.Btn("Oynat", () => PlayItem(movie, _library!.Movies, _library.Movies.IndexOf(movie)), "white", Skin.Icons.Play));
        else row.Children.Add(Skin.Btn("Bölümler", () => OpenDetail(item), "white", Skin.Icons.Play));
        row.Children.Add(Skin.Btn("Daha Fazla Bilgi", () => OpenDetail(item), "ghost", Skin.Icons.Info));
        sp.Children.Add(row);
        grid.Children.Add(sp);
        return grid;
    }

    internal static Border Badge(string text, double size = 12) => new()
    {
        Background = Skin.Red, CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeight.Bold, Foreground = Brushes.White }
    };

    private static Control RatingBadge(string rating)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        sp.Children.Add(Skin.Icon(Skin.Icons.Star, 14, Skin.Warn));
        sp.Children.Add(new TextBlock { Text = rating.Length > 4 ? rating[..4] : rating, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Skin.Warn, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    // ── Yatay satırlar ──
    private Control PosterRow(string title, List<object> items)
        => HRow(title, items.Select((it, i) => PosterCard(it, () => OnPosterClicked(it, items, i))));

    private Control ChannelRow(string title, List<MediaItem> items)
        => HRow(title, items.Select((it, i) => ChannelTile(it, () => PlayItem(it, items, i))));

    private static Control HRow(string title, IEnumerable<Control> cards)
    {
        var sp = new StackPanel { Spacing = 4 };
        sp.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.Bold, Margin = new Thickness(64, 0, 0, 0) });
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(64, 12, 64, 18) };
        foreach (var c in cards) strip.Children.Add(c);
        var sv = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = strip };
        var host = new Grid();
        host.Children.Add(sv);
        Button Arrow(string glyph, int dir, HorizontalAlignment ha)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = glyph, FontSize = 40, FontWeight = FontWeight.Bold, Foreground = Brushes.White },
                Width = 54, VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = ha, Margin = new Thickness(0, 12, 0, 40),
                Background = new SolidColorBrush(Color.Parse("#B3141414")), CornerRadius = new CornerRadius(0), Opacity = 0,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            };
            b.Click += (_, _) => sv.Offset = new Vector(Math.Max(0, sv.Offset.X + dir * Math.Max(300, sv.Bounds.Width * 0.8)), 0);
            return b;
        }
        var left = Arrow("‹", -1, HorizontalAlignment.Left);
        var right = Arrow("›", 1, HorizontalAlignment.Right);
        host.Children.Add(left); host.Children.Add(right);
        host.PointerEntered += (_, _) => { left.Opacity = sv.Offset.X > 1 ? 1 : 0; right.Opacity = 1; };
        host.PointerExited += (_, _) => { left.Opacity = 0; right.Opacity = 0; };
        sv.ScrollChanged += (_, _) => { if (right.Opacity > 0) left.Opacity = sv.Offset.X > 1 ? 1 : 0; };
        sp.Children.Add(host);
        return sp;
    }

    // ── Kartlar ──
    internal const double PosterW = 168, PosterH = 252;

    internal Control PosterCard(object item, Action click)
    {
        var (title, img, rating, _, _) = Describe(item);
        bool isLive = item is MediaItem { IsLive: true };

        var inner = new Grid();
        inner.Children.Add(new Border { Background = isLive ? new SolidColorBrush(Color.Parse("#222222")) : Skin.PlaceholderBrush(title) });
        var fallback = new TextBlock
        {
            Text = title, FontSize = 17, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(12), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.White,
            MaxLines = 5, TextTrimming = TextTrimming.CharacterEllipsis
        };
        inner.Children.Add(fallback);
        var image = new Image { Stretch = isLive ? Stretch.Uniform : Stretch.UniformToFill, Margin = isLive ? new Thickness(18) : new Thickness(0) };
        inner.Children.Add(image);
        ImageCache.Load(img, 240, b => { image.Source = b; fallback.IsVisible = false; });

        inner.Children.Add(new Border { Background = Skin.VGradient("#00000000", "#E6000000"), Height = 70, VerticalAlignment = VerticalAlignment.Bottom });
        if (HasRating(rating))
        {
            var rb = RatingBadge(rating!);
            rb.HorizontalAlignment = HorizontalAlignment.Left; rb.VerticalAlignment = VerticalAlignment.Bottom; rb.Margin = new Thickness(10, 0, 0, 8);
            inner.Children.Add(rb);
        }
        if (item is SeriesEntry)
        {
            var b = Badge("DİZİ", 10);
            b.CornerRadius = new CornerRadius(0, 0, 0, 6); b.HorizontalAlignment = HorizontalAlignment.Right; b.VerticalAlignment = VerticalAlignment.Top;
            inner.Children.Add(b);
        }
        if (isLive)
        {
            var b = Badge("CANLI", 10);
            b.Margin = new Thickness(8); b.HorizontalAlignment = HorizontalAlignment.Left; b.VerticalAlignment = VerticalAlignment.Top;
            inner.Children.Add(b);
        }

        var card = new Border { Width = PosterW, Height = PosterH, CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = inner, Classes = { "card" } };
        card.Tapped += (_, _) => click();
        ToolTip.SetTip(card, title);
        var sp = new StackPanel { Width = PosterW, Spacing = 6 };
        sp.Children.Add(card);
        sp.Children.Add(new TextBlock { Text = title, FontSize = 13, Foreground = Skin.Muted, TextTrimming = TextTrimming.CharacterEllipsis });
        return sp;
    }

    internal Control ChannelTile(MediaItem ch, Action click)
    {
        var inner = new Grid();
        inner.Children.Add(new Border { Background = Skin.HGradient("#FF2A2A2A", "#FF1B1B1B") });
        var name = new TextBlock { Text = ch.Title, FontSize = 16, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
        inner.Children.Add(name);
        var image = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(26, 18, 26, 26) };
        inner.Children.Add(image);
        ImageCache.Load(ch.Logo, 200, b => { image.Source = b; name.IsVisible = false; });
        var badge = Badge("CANLI", 10);
        badge.Margin = new Thickness(8); badge.HorizontalAlignment = HorizontalAlignment.Left; badge.VerticalAlignment = VerticalAlignment.Top;
        inner.Children.Add(badge);
        var card = new Border { Width = 236, Height = 133, CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = inner, Classes = { "card" } };
        card.Tapped += (_, _) => click();
        var sp = new StackPanel { Width = 236, Spacing = 6 };
        sp.Children.Add(card);
        sp.Children.Add(new TextBlock { Text = ch.Title, FontSize = 13, Foreground = Skin.Muted, TextTrimming = TextTrimming.CharacterEllipsis });
        return sp;
    }

    internal void PosterClickedFromGrid(object item, IList<object> list) => OnPosterClicked(item, list, list.IndexOf(item));

    private void OnPosterClicked(object item, IList<object> list, int index)
    {
        if (item is MediaItem { IsLive: true } live)
        {
            var lives = list.OfType<MediaItem>().Where(x => x.IsLive).ToList();
            PlayItem(live, lives, Math.Max(0, lives.IndexOf(live)));
        }
        else OpenDetail(item, list);
    }

    // ═══════════════════════ Arama ═══════════════════════

    private Control BuildSearch(string q)
    {
        var lib = _library;
        var items = new List<object>();
        if (lib != null && q.Length > 0)
        {
            bool M(string s) => s.Contains(q, StringComparison.CurrentCultureIgnoreCase);
            items.AddRange(lib.Movies.Where(m => M(m.Title)).Take(300));
            items.AddRange(lib.Series.Where(s => M(s.Name)).Take(300));
            items.AddRange(lib.Live.Where(l => M(l.Title)).Take(300));
        }
        var grid = new PosterGrid(this) { Margin = new Thickness(58, 0, 24, 0) };
        grid.SetItems(items);
        var dock = new DockPanel();
        var head = new TextBlock { Text = lib == null ? "Önce IPTV listeni yükle." : $"\"{q}\" için {items.Count} sonuç", FontSize = 22, FontWeight = FontWeight.Bold, Margin = new Thickness(64, 26, 0, 12) };
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        dock.Children.Add(grid);
        return dock;
    }

    // ═══════════════════════ Detay sayfası ═══════════════════════

    private void OpenDetail(object item, IList<object>? siblings = null)
    {
        if (!_detailOpen) _pageBeforeDetail = _pageHost.Content as Control;
        _detailOpen = true;
        if (_playerVisible) ShowBrowse();
        _pageHost.Content = BuildDetail(item, siblings);
    }

    private void CloseDetail()
    {
        _detailOpen = false;
        if (_pageBeforeDetail != null) _pageHost.Content = _pageBeforeDetail;
        else ShowPage(_page);
    }

    private Control BuildDetail(object item, IList<object>? siblings)
    {
        var (title, img, rating, group, plot) = Describe(item);

        var root = new Grid();
        root.Children.Add(new Border { Background = Skin.PlaceholderBrush(title), Opacity = 0.35 });
        var bg = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.45, Effect = new BlurEffect { Radius = 40 } };
        ImageCache.Load(img, 900, b => bg.Source = b);
        root.Children.Add(bg);
        root.Children.Add(new Border { Background = Skin.HGradient("#F0141414", "#B3141414") });
        root.Children.Add(new Border { Background = Skin.VGradient("#00141414", "#FF141414") });

        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(64, 24, 48, 0) };
        var left = new StackPanel { Spacing = 16, Width = 300 };
        var back = Skin.Btn("Geri", CloseDetail, "ghost", Skin.Icons.Back);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        left.Children.Add(back);
        var poster = new Border { Width = 300, Height = 450, CornerRadius = new CornerRadius(10), ClipToBounds = true, BoxShadow = BoxShadows.Parse("0 20 50 0 #CC000000"), Background = Skin.PlaceholderBrush(title) };
        var pg = new Grid();
        pg.Children.Add(new TextBlock { Text = title, FontSize = 24, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18), Foreground = Brushes.White });
        var pimg = new Image { Stretch = Stretch.UniformToFill };
        ImageCache.Load(img, 400, b => pimg.Source = b);
        pg.Children.Add(pimg);
        poster.Child = pg;
        left.Children.Add(poster);
        content.Children.Add(left);

        var right = new DockPanel { Margin = new Thickness(44, 56, 0, 0) };
        var info = new StackPanel { Spacing = 14 };
        DockPanel.SetDock(info, Dock.Top);
        info.Children.Add(new TextBlock { Text = title, FontSize = 44, FontWeight = FontWeight.Black, TextWrapping = TextWrapping.Wrap });
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        meta.Children.Add(Badge(item is MediaItem ? "FİLM" : "DİZİ"));
        if (HasRating(rating)) meta.Children.Add(RatingBadge(rating!));
        if (group.Length > 0) meta.Children.Add(Skin.T(group, 15, Skin.Muted));
        info.Children.Add(meta);
        var plotText = new TextBlock { Text = plot ?? "", FontSize = 16, TextWrapping = TextWrapping.Wrap, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = !string.IsNullOrWhiteSpace(plot) };
        info.Children.Add(plotText);
        right.Children.Add(info);

        if (item is MediaItem movie)
        {
            var list = siblings?.OfType<MediaItem>().Where(x => !x.IsLive).ToList() ?? new List<MediaItem>();
            if (!list.Contains(movie)) list = new List<MediaItem> { movie };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 26, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            row.Children.Add(Skin.Btn(_transport is LocalTransport ? "Oynat" : "Birlikte İzle", () => PlayItem(movie, list, list.IndexOf(movie)), "white", Skin.Icons.Play));
            if (_transport is LocalTransport) row.Children.Add(Skin.Btn("Oda kur, birlikte izle", () => SetPartyOpen(true), "ghost", Skin.Icons.Group));
            right.Children.Add(row);
        }
        else
        {
            var series = (SeriesEntry)item;
            var episodesHost = new DockPanel { Margin = new Thickness(0, 26, 0, 0) };
            episodesHost.Children.Add(Skin.T("Bölümler yükleniyor…", 15, Skin.Muted));
            right.Children.Add(episodesHost);
            _ = LoadEpisodesInto(series, episodesHost, plotText);
        }
        Grid.SetColumn(right, 1);
        content.Children.Add(right);
        root.Children.Add(content);
        return root;
    }

    private async Task LoadEpisodesInto(SeriesEntry series, DockPanel host, TextBlock plotText)
    {
        List<MediaItem> eps;
        try { eps = await Task.Run(() => series.GetEpisodesAsync()); }
        catch (Exception ex) { host.Children.Clear(); host.Children.Add(Skin.T("Bölümler alınamadı: " + ex.Message, 15, Skin.Bad, wrap: true)); return; }
        if (!string.IsNullOrWhiteSpace(series.Plot)) { plotText.Text = series.Plot; plotText.IsVisible = true; }
        host.Children.Clear();
        if (eps.Count == 0) { host.Children.Add(Skin.T("Bu dizide bölüm bulunamadı.", 15, Skin.Muted)); return; }

        var seasons = eps.GroupBy(e => e.Season).OrderBy(g => g.Key).ToList();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 14) };
        head.Children.Add(new TextBlock { Text = "Bölümler", FontSize = 24, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) });
        var list = new ListBox { Classes = { "plain" }, Width = 860, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 20) };
        var seasonButtons = new List<Button>();
        void ShowSeason(int idx)
        {
            for (int i = 0; i < seasonButtons.Count; i++) { seasonButtons[i].Classes.Set("primary", i == idx); seasonButtons[i].Classes.Set("ghost", i != idx); }
            list.ItemsSource = seasons[idx].ToList();
        }
        for (int i = 0; i < seasons.Count; i++)
        {
            int idx = i;
            var b = new Button { Content = seasons[i].Key > 0 ? $"Sezon {seasons[i].Key}" : "Bölümler", Padding = new Thickness(14, 7) };
            b.Click += (_, _) => ShowSeason(idx);
            seasonButtons.Add(b);
            head.Children.Add(b);
        }
        var headScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = head };
        DockPanel.SetDock(headScroll, Dock.Top);
        list.ItemTemplate = new FuncDataTemplate<MediaItem>((ep, _) =>
        {
            if (ep == null) return new Border();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*,Auto") };
            g.Children.Add(new TextBlock { Text = ep.Episode > 0 ? ep.Episode.ToString() : "•", FontSize = 22, FontWeight = FontWeight.Bold, Foreground = Skin.Muted, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
            var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            t.Children.Add(new TextBlock { Text = ep.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            t.Children.Add(new TextBlock { Text = ep.Season > 0 ? $"Sezon {ep.Season} · Bölüm {ep.Episode}" : "", FontSize = 12, Foreground = Skin.Muted });
            Grid.SetColumn(t, 1); g.Children.Add(t);
            var play = Skin.Icon(Skin.Icons.Play, 22, Skin.Text);
            play.Margin = new Thickness(0, 0, 18, 0);
            Grid.SetColumn(play, 2); g.Children.Add(play);
            var row = new Border { Child = g, Height = 66, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Color.Parse("#B31E1E1E")), Margin = new Thickness(0, 0, 8, 6), Classes = { "row" }, Cursor = new Cursor(StandardCursorType.Hand) };
            row.Tapped += (_, _) => PlayItem(ep, eps, eps.IndexOf(ep));
            return row;
        });
        host.Children.Add(headScroll);
        host.Children.Add(list);
        ShowSeason(0);
    }

    // ═══════════════════════ Oynatma ═══════════════════════

    internal void PlayItem(MediaItem item, IList<MediaItem> visible, int index)
    {
        if (_session.State.HostOnly && !_session.IsAuthority) { ShowToast("Oda sahibi kontrolü kilitledi; yalnızca o yeni yayın açabilir.", Skin.Warn); return; }
        if (index < 0) { visible = new List<MediaItem> { item }; index = 0; }
        int start = Math.Max(0, index - 150);
        var window = visible.Skip(start).Take(400).Select(MediaRef.From).ToList();
        _session.Load(MediaRef.From(item), window, index - start);
        ShowPlayer();
    }

    // ═══════════════════════ Mini oynatıcı (tarama sırasında) ═══════════════════════

    private Border _mini = null!;
    private TextBlock _miniTitle = null!;
    private TextBlock _miniSub = null!;
    private Button _miniPlay = null!;

    private Control BuildMiniPlayer()
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var thumb = new Border { Width = 160, Height = 90, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = Brushes.Black, Child = _surface.CreateView(Stretch.UniformToFill), Cursor = new Cursor(StandardCursorType.Hand) };
        thumb.Tapped += (_, _) => ShowPlayer();
        g.Children.Add(thumb);
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0), Spacing = 4 };
        _miniTitle = new TextBlock { FontSize = 16, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis };
        _miniSub = new TextBlock { FontSize = 12, Foreground = Skin.Muted, TextTrimming = TextTrimming.CharacterEllipsis };
        t.Children.Add(_miniTitle); t.Children.Add(_miniSub);
        Grid.SetColumn(t, 1); g.Children.Add(t);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        _miniPlay = Skin.IconButton(Skin.Icons.Pause, "Oynat / Duraklat", () => _session.TogglePause(), 26);
        btns.Children.Add(_miniPlay);
        btns.Children.Add(Skin.IconButton(Skin.Icons.Stop, "Durdur (herkes için)", () => _session.Stop(), 24));
        var back = Skin.Btn("Oynatıcıya dön", ShowPlayer, "primary");
        back.Margin = new Thickness(6, 0, 0, 0);
        btns.Children.Add(back);
        Grid.SetColumn(btns, 2); g.Children.Add(btns);
        _mini = new Border
        {
            Child = g, Padding = new Thickness(10), Margin = new Thickness(24), CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.Parse("#F2202020")), BorderBrush = Skin.Line, BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 14 40 0 #CC000000"), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 760, IsVisible = false,
        };
        return _mini;
    }
}

/// <summary>Kategori listesi + sanallaştırılmış afiş ızgarası (filmler/diziler) veya kanal listesi (canlı TV).</summary>
internal sealed class CatalogPage : Grid
{
    private readonly MainWindow _w;
    private readonly MainWindow.NavPage _kind;
    private readonly ListBox _cats = new() { Classes = { "cats" } };
    private readonly PosterGrid? _grid;
    private readonly ListBox? _channels;
    private readonly TextBlock _header = new() { FontSize = 28, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 22, 0, 4) };
    private readonly TextBlock _count = new() { FontSize = 13, Foreground = Skin.Muted, Margin = new Thickness(0, 0, 0, 14) };
    private string _query = "";
    private string? _cat;
    private bool _ready;
    private List<MediaItem> _visibleLive = new();

    public CatalogPage(MainWindow w, MainWindow.NavPage kind)
    {
        _w = w;
        _kind = kind;
        ColumnDefinitions = new ColumnDefinitions("260,*");
        var lib = w.CurrentLibrary;

        var catTitle = new TextBlock { Text = "KATEGORİLER", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Skin.Dim, Margin = new Thickness(14, 26, 0, 10), LetterSpacing = 1 };
        var catDock = new DockPanel { Margin = new Thickness(18, 0, 8, 0) };
        DockPanel.SetDock(catTitle, Dock.Top);
        catDock.Children.Add(catTitle);
        catDock.Children.Add(_cats);
        Children.Add(new Border { Child = catDock, BorderBrush = Skin.Line, BorderThickness = new Thickness(0, 0, 1, 0) });

        _cats.ItemTemplate = new FuncDataTemplate<CatItem>((c, _) =>
        {
            if (c == null) return new Border();
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            g.Children.Add(new TextBlock { Text = c.Name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis });
            var n = new TextBlock { Text = c.Count.ToString("N0"), FontSize = 12, Foreground = Skin.Dim, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(n, 1); g.Children.Add(n);
            return g;
        });
        _cats.SelectionChanged += (_, _) => { if (_cats.SelectedItem is CatItem c) { _cat = c.All ? null : c.Name; Refresh(); } };

        var main = new DockPanel { Margin = new Thickness(30, 0, 12, 0) };
        var head = new StackPanel();
        head.Children.Add(_header); head.Children.Add(_count);
        DockPanel.SetDock(head, Dock.Top);
        main.Children.Add(head);
        if (_kind == MainWindow.NavPage.Live)
        {
            _channels = new ListBox { Classes = { "plain" } };
            _channels.ItemTemplate = new FuncDataTemplate<MediaItem>((ch, _) => ch == null ? new Border() : ChannelRowControl(ch));
            main.Children.Add(_channels);
        }
        else
        {
            _grid = new PosterGrid(w);
            main.Children.Add(_grid);
        }
        Grid.SetColumn(main, 1);
        Children.Add(main);

        IEnumerable<string> groups = _kind switch
        {
            MainWindow.NavPage.Live => lib?.Live.Select(x => x.Group) ?? Enumerable.Empty<string>(),
            MainWindow.NavPage.Movies => lib?.Movies.Select(x => x.Group) ?? Enumerable.Empty<string>(),
            _ => lib?.Series.Select(x => x.Group) ?? Enumerable.Empty<string>(),
        };
        var counted = groups.GroupBy(g => g.Length == 0 ? "Diğer" : g).Select(g => new CatItem(g.Key, g.Count(), false)).ToList();
        var cats = new List<CatItem> { new("Tümü", counted.Sum(c => c.Count), true) };
        cats.AddRange(counted); // sunucunun kategori sırası korunur
        _cats.ItemsSource = cats;
        _header.Text = _kind switch { MainWindow.NavPage.Live => "Canlı TV", MainWindow.NavPage.Movies => "Filmler", _ => "Diziler" };
        if (lib == null) _count.Text = "Liste yüklenmedi. Sağ üstten IPTV profilini seç ya da ekle.";
        _ready = true;
        _cats.SelectedIndex = 0;
    }

    private Control ChannelRowControl(MediaItem ch)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("100,*,Auto") };
        var logoBox = new Border { Width = 84, Height = 50, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.Parse("#262626")), Margin = new Thickness(8, 0) };
        var lg = new Grid();
        var tv = Skin.Icon(Skin.Icons.Tv, 22, Skin.Dim);
        lg.Children.Add(tv);
        var img = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(6) };
        lg.Children.Add(img);
        logoBox.Child = lg;
        ImageCache.Load(ch.Logo, 120, b => { img.Source = b; tv.IsVisible = false; });
        g.Children.Add(logoBox);
        var t = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3, Margin = new Thickness(6, 0) };
        t.Children.Add(new TextBlock { Text = ch.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        t.Children.Add(new TextBlock { Text = ch.Group, FontSize = 12, Foreground = Skin.Muted, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(t, 1); g.Children.Add(t);
        var live = MainWindow.Badge("CANLI", 10);
        live.Margin = new Thickness(0, 0, 18, 0);
        Grid.SetColumn(live, 2); g.Children.Add(live);
        var row = new Border { Child = g, Height = 66, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 8, 4), Background = new SolidColorBrush(Color.Parse("#1C1C1C")), Classes = { "row" }, Cursor = new Cursor(StandardCursorType.Hand) };
        row.Tapped += (_, _) => _w.PlayItem(ch, _visibleLive, _visibleLive.IndexOf(ch));
        return row;
    }

    public void SetQuery(string q) { if (q == _query) return; _query = q; Refresh(); }

    private void Refresh()
    {
        var lib = _w.CurrentLibrary;
        if (lib == null || !_ready) return;
        bool Match(string title, string group) =>
            (_cat == null || (group.Length == 0 ? "Diğer" : group) == _cat) &&
            (_query.Length == 0 || title.Contains(_query, StringComparison.CurrentCultureIgnoreCase));
        string suffix = (_cat != null ? $" · {_cat}" : "") + (_query.Length > 0 ? $" · \"{_query}\"" : "");
        if (_kind == MainWindow.NavPage.Live)
        {
            _visibleLive = lib.Live.Where(x => Match(x.Title, x.Group)).ToList();
            _channels!.ItemsSource = _visibleLive;
            _count.Text = $"{_visibleLive.Count:N0} kanal{suffix}";
        }
        else if (_kind == MainWindow.NavPage.Movies)
        {
            var items = lib.Movies.Where(x => Match(x.Title, x.Group)).Cast<object>().ToList();
            _grid!.SetItems(items);
            _count.Text = $"{items.Count:N0} film{suffix}";
        }
        else
        {
            var items = lib.Series.Where(x => Match(x.Name, x.Group)).Cast<object>().ToList();
            _grid!.SetItems(items);
            _count.Text = $"{items.Count:N0} dizi{suffix}";
        }
    }

    private sealed record CatItem(string Name, int Count, bool All);
}

/// <summary>Satır tabanlı sanallaştırılmış afiş ızgarası: on binlerce öğede bile yalnızca görünen satırlar oluşturulur.</summary>
internal sealed class PosterGrid : ListBox
{
    private readonly MainWindow _w;
    private List<object> _items = new();
    private int _cols;
    protected override Type StyleKeyOverride => typeof(ListBox);

    public PosterGrid(MainWindow w)
    {
        _w = w;
        Classes.Add("plain");
        ItemTemplate = new FuncDataTemplate<object[]>((row, _) =>
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(8, 10, 8, 12) };
            if (row == null) return sp;
            foreach (var it in row)
            {
                var item = it;
                sp.Children.Add(_w.PosterCard(item, () => _w.PosterClickedFromGrid(item, _items)));
            }
            return sp;
        });
        SizeChanged += (_, e) => { if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 1) Rechunk(); };
    }

    public void SetItems(List<object> items) { _items = items; Rechunk(force: true); }

    private void Rechunk(bool force = false)
    {
        double w = Bounds.Width > 0 ? Bounds.Width : 1100;
        int cols = Math.Max(1, (int)((w - 40) / (MainWindow.PosterW + 16)));
        if (!force && cols == _cols) return;
        _cols = cols;
        var rows = new List<object[]>();
        for (int i = 0; i < _items.Count; i += cols) rows.Add(_items.GetRange(i, Math.Min(cols, _items.Count - i)).ToArray());
        ItemsSource = rows;
    }
}
