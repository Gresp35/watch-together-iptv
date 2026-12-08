using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Voice;

namespace SteamWatchTogether.UI;

public sealed partial class MainWindow : Window
{
    private readonly AppOptions _opts;
    private readonly ProfileStore _store;
    private readonly AppSettings _settings;
    private readonly HttpClient _http = LibraryLoader.CreateHttpClient();
    private readonly VlcPlayerController _player;
    private readonly VideoFrameSink _sink = new();
    private readonly VideoSurface _surface;

    private ISyncTransport _transport = null!;
    private SyncSession _session = null!;
    private MediaChat? _voice;
    private Library? _library;
    private CancellationTokenSource? _libCts;
    private AutomationServer? _automation;
    private bool _closing;
    private readonly List<DispatcherTimer> _timers = new();

    // Kök yerleşim
    private readonly Grid _root = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    private readonly Grid _body = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
    private readonly Panel _stage = new();                 // tarama sayfaları + oynatıcı
    private readonly ContentControl _pageHost = new();
    private readonly Panel _modalLayer = new() { IsVisible = false };
    private readonly StackPanel _toasts = new() { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 84, 0, 0) };
    private Border _nav = null!;

    public MainWindow() : this(new AppOptions()) { }

    public MainWindow(AppOptions opts)
    {
        _opts = opts;
        _store = new ProfileStore(opts.SettingsFile);
        _settings = _store.Load();
        if (!string.IsNullOrWhiteSpace(opts.Name)) _settings.DisplayName = opts.Name;

        Title = "Watch Together — IPTV";
        Width = 1440; Height = 860; MinWidth = 1040; MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Skin.Bg;
        Foreground = Skin.Text;
        try { Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://SteamWatchTogether/Assets/icon.png"))); } catch { }

        _player = new VlcPlayerController(headless: false, sink: _sink);
        _surface = new VideoSurface(_sink);

        BuildLayout();
        StartSolo();
        UpdateSteamUi();

        AddTimer(30, () => { SteamService.RunCallbacks(); PumpVoice(); });
        AddTimer(250, () => { _session.Tick(); UpdatePlaybackUi(); UpdateOverlayAutoHide(); });
        AddTimer(500, RefreshMembers);

        _player.Volume = Math.Clamp(_settings.Volume, 0, 100);
        _volume.Value = _player.Volume;
        _autoNext.IsChecked = _settings.AutoNextEpisode;
        _player.Error += msg => Ui(() => ShowToast("⚠ " + msg, Skin.Bad));

        if (opts.AutomationPort is int ap) _automation = new AutomationServer(this, ap);
        AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUpTunnel, RoutingStrategies.Tunnel);
        Closing += (_, _) => OnClosing();
        Opened += async (_, _) => await OnOpenedAsync();
        if (SteamService.IsInitialized) HookSteamCallbacks();
    }

    private void AddTimer(int ms, Action tick)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { if (_closing) return; try { tick(); } catch (Exception ex) { AppLog.Crash(ex); } };
        t.Start();
        _timers.Add(t);
    }

    // ═══════════════════════ Yerleşim ═══════════════════════

    private void BuildLayout()
    {
        _nav = BuildNav();
        Grid.SetRow(_nav, 0);
        _root.Children.Add(_nav);

        _stage.Children.Add(_pageHost);
        _stage.Children.Add(BuildMiniPlayer());
        _stage.Children.Add(BuildPlayerView());
        Grid.SetColumn(_stage, 0);
        _body.Children.Add(_stage);

        var party = BuildPartyPanel();
        Grid.SetColumn(party, 1);
        _body.Children.Add(party);

        Grid.SetRow(_body, 1);
        _root.Children.Add(_body);

        var overlay = new Panel();
        overlay.Children.Add(_root);
        overlay.Children.Add(_toasts);
        overlay.Children.Add(_modalLayer);
        Content = overlay;

        ShowPage(NavPage.Home);
        SetPartyOpen(true);
    }

    // ── Üst menü ──
    internal enum NavPage { Home, Live, Movies, Series, Search }
    private NavPage _page = NavPage.Home;
    private readonly Dictionary<NavPage, Button> _navButtons = new();
    private readonly TextBox _search = new() { Watermark = "Film, dizi, kanal ara", Width = 260, FontSize = 13 };
    private readonly Button _profileButton = new() { Classes = { "ghost" }, Padding = new Thickness(12, 8) };
    private readonly Button _roomPill = new() { Padding = new Thickness(14, 8), CornerRadius = new CornerRadius(20) };
    private readonly TextBlock _libStatus = new() { FontSize = 12, Foreground = Skin.Muted, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 340, TextTrimming = TextTrimming.CharacterEllipsis };
    private string _libStatusText = "";
    private DispatcherTimer? _searchDebounce;

    private Border BuildNav()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(32, 0, 20, 0), Height = 68 };
        var logo = Skin.Logo(24);
        logo.Margin = new Thickness(0, 0, 28, 0);
        grid.Children.Add(logo);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (p, text) in new[] { (NavPage.Home, "Ana Sayfa"), (NavPage.Live, "Canlı TV"), (NavPage.Movies, "Filmler"), (NavPage.Series, "Diziler") })
        {
            var b = new Button { Content = text, Classes = { "nav" } };
            b.Click += (_, _) => { _search.Text = ""; ShowPage(p); };
            _navButtons[p] = b;
            tabs.Children.Add(b);
        }
        Grid.SetColumn(tabs, 1);
        grid.Children.Add(tabs);

        var mid = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        mid.Children.Add(_libStatus);
        Grid.SetColumn(mid, 2);
        grid.Children.Add(mid);

        _search.InnerLeftContent = new PathIcon { Data = StreamGeometry.Parse(Skin.Icons.Search), Width = 16, Height = 16, Margin = new Thickness(10, 0, 0, 0), Foreground = Skin.Muted };
        _search.TextChanged += (_, _) =>
        {
            _searchDebounce?.Stop();
            _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _searchDebounce.Tick += (_, _) => { _searchDebounce?.Stop(); OnSearchChanged(); };
            _searchDebounce.Start();
        };

        _profileButton.Content = ProfileButtonContent();
        _profileButton.Flyout = BuildProfileFlyout();
        _roomPill.Click += (_, _) => SetPartyOpen(!_partyOpen);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_search);
        right.Children.Add(_profileButton);
        right.Children.Add(_roomPill);
        Grid.SetColumn(right, 3);
        grid.Children.Add(right);

        return new Border
        {
            Child = grid,
            Background = Skin.VGradient("#FF0B0B0B", "#FF141414"),
            BorderBrush = Skin.Line, BorderThickness = new Thickness(0, 0, 0, 1),
        };
    }

    private Control ProfileButtonContent()
    {
        var p = CurrentProfile;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sp.Children.Add(Skin.Avatar(p?.Name ?? "+", 24));
        sp.Children.Add(new TextBlock { Text = p?.Name ?? "IPTV ekle", VerticalAlignment = VerticalAlignment.Center, MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis });
        sp.Children.Add(new TextBlock { Text = "▾", VerticalAlignment = VerticalAlignment.Center, Foreground = Skin.Muted });
        return sp;
    }

    private IptvProfile? CurrentProfile => _settings.Profiles.FirstOrDefault(p => p.Name == _settings.LastProfile) ?? _settings.Profiles.FirstOrDefault();

    private MenuFlyout BuildProfileFlyout()
    {
        var f = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        f.Opening += (_, _) =>
        {
            f.Items.Clear();
            foreach (var p in _settings.Profiles)
            {
                var prof = p;
                var mi = new MenuItem { Header = (prof == CurrentProfile ? "✓  " : "     ") + prof };
                mi.Click += (_, _) => { _settings.LastProfile = prof.Name; SaveSettings(); RefreshProfileButton(); _ = LoadSelectedProfileAsync(); };
                f.Items.Add(mi);
            }
            if (_settings.Profiles.Count > 0) f.Items.Add(new Separator());
            f.Items.Add(Mi("IPTV profilleri / giriş…", OpenProfiles));
            f.Items.Add(Mi("Listeyi yenile", () => _ = LoadSelectedProfileAsync()));
            f.Items.Add(Mi("Bağlantı aç (URL)…", () => _ = OpenUrlAsync()));
        };
        return f;
    }

    private static MenuItem Mi(string header, Action a)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => a();
        return mi;
    }

    private void RefreshProfileButton() => _profileButton.Content = ProfileButtonContent();

    private void SetLibStatus(string text, IBrush brush)
    {
        _libStatusText = text;
        _libStatus.Text = text;
        _libStatus.Foreground = brush;
        ToolTip.SetTip(_libStatus, text);
    }

    // ═══════════════════════ Bildirim (toast) ═══════════════════════

    private void ShowToast(string text, IBrush? accent = null, int ms = 4000)
    {
        var bar = new Border { Width = 4, Background = accent ?? Skin.Red, CornerRadius = new CornerRadius(2) };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(bar);
        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Skin.Text };
        Grid.SetColumn(tb, 1);
        grid.Children.Add(tb);
        var toast = new Border
        {
            Child = grid, Background = new SolidColorBrush(Color.Parse("#F0222222")), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 12, 16, 12), BoxShadow = BoxShadows.Parse("0 8 24 0 #99000000"),
            Opacity = 0, Transitions = new Avalonia.Animation.Transitions { new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(220) } }
        };
        _toasts.Children.Add(toast);
        while (_toasts.Children.Count > 4) _toasts.Children.RemoveAt(0);
        Dispatcher.UIThread.Post(() => toast.Opacity = 1, DispatcherPriority.Background);
        DispatcherTimer.RunOnce(() =>
        {
            toast.Opacity = 0;
            DispatcherTimer.RunOnce(() => _toasts.Children.Remove(toast), TimeSpan.FromMilliseconds(260));
        }, TimeSpan.FromMilliseconds(ms));
    }

    // ═══════════════════════ Modal pencereler (pencere içi) ═══════════════════════

    private TaskCompletionSource<object?>? _modalTcs;

    internal bool ModalOpen => _modalLayer.IsVisible;

    private Task<object?> ShowModal(Control content, double width = 520, string? title = null)
    {
        CloseModal(null);
        var tcs = _modalTcs = new TaskCompletionSource<object?>();
        var card = new Border
        {
            Width = width, MaxHeight = Math.Max(300, Bounds.Height - 60),
            Background = new SolidColorBrush(Color.Parse("#1C1C1C")), CornerRadius = new CornerRadius(10),
            BorderBrush = Skin.Line, BorderThickness = new Thickness(1),
            BoxShadow = BoxShadows.Parse("0 20 60 0 #CC000000"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var dock = new DockPanel { Margin = new Thickness(28, 22, 28, 26) };
        if (title != null)
        {
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 16) };
            head.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
            var x = Skin.IconButton(Skin.Icons.Close, "Kapat", () => CloseModal(null), 18);
            Grid.SetColumn(x, 1);
            head.Children.Add(x);
            DockPanel.SetDock(head, Dock.Top);
            dock.Children.Add(head);
        }
        dock.Children.Add(content);
        card.Child = dock;
        var backdrop = new Border { Background = new SolidColorBrush(Color.Parse("#B3000000")) };
        backdrop.PointerPressed += (_, e) => { if (e.Source == backdrop) CloseModal(null); };
        _modalLayer.Children.Clear();
        _modalLayer.Children.Add(backdrop);
        _modalLayer.Children.Add(card);
        _modalLayer.IsVisible = true;
        return tcs.Task;
    }

    internal void CloseModal(object? result)
    {
        if (!_modalLayer.IsVisible && _modalTcs == null) return;
        _modalLayer.IsVisible = false;
        _modalLayer.Children.Clear();
        var t = _modalTcs; _modalTcs = null;
        t?.TrySetResult(result);
    }

    private async Task<string?> AskTextAsync(string title, string prompt, string initial = "", string? watermark = null)
    {
        var box = new TextBox { Text = initial, Watermark = watermark, FontSize = 15 };
        var sp = new StackPanel { Spacing = 14 };
        sp.Children.Add(Skin.T(prompt, 14, Skin.Muted, wrap: true));
        sp.Children.Add(box);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(Skin.Btn("Vazgeç", () => CloseModal(null)));
        row.Children.Add(Skin.Btn("Tamam", () => CloseModal(box.Text ?? ""), "primary"));
        sp.Children.Add(row);
        box.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) { CloseModal(box.Text ?? ""); e.Handled = true; } }, RoutingStrategies.Tunnel);
        var task = ShowModal(sp, 520, title);
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
        var r = await task as string;
        return string.IsNullOrWhiteSpace(r) ? null : r.Trim();
    }

    private async Task<bool> ConfirmAsync(string title, string message, string yes = "Evet", string no = "Hayır")
    {
        var sp = new StackPanel { Spacing = 18 };
        sp.Children.Add(Skin.T(message, 15, Skin.Text, wrap: true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(Skin.Btn(no, () => CloseModal(false)));
        row.Children.Add(Skin.Btn(yes, () => CloseModal(true), "primary"));
        sp.Children.Add(row);
        return await ShowModal(sp, 480, title) is true;
    }

    private Task InfoAsync(string title, string message)
    {
        var sp = new StackPanel { Spacing = 18 };
        sp.Children.Add(Skin.T(message, 14, Skin.Text, wrap: true));
        var ok = Skin.Btn("Tamam", () => CloseModal(null), "primary");
        ok.HorizontalAlignment = HorizontalAlignment.Right;
        sp.Children.Add(ok);
        return ShowModal(sp, 500, title);
    }

    // ═══════════════════════ Klavye ═══════════════════════

    private bool _pttHeld;

    private bool FocusInText() => FocusManager?.GetFocusedElement() is TextBox;

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ModalOpen) { CloseModal(null); e.Handled = true; return; }
            if (WindowState == WindowState.FullScreen) { ToggleFullscreen(); e.Handled = true; return; }
            if (_playerVisible) { ShowBrowse(); e.Handled = true; return; }
            if (_detailOpen) { CloseDetail(); e.Handled = true; return; }
        }
        if (ModalOpen || FocusInText()) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        bool handled = true;
        switch (e.Key)
        {
            case Key.Space: _session.TogglePause(); break;
            case Key.F11: case Key.F: ToggleFullscreen(); break;
            case Key.Right when _playerVisible || ctrl: _session.SeekRelative(10_000); break;
            case Key.Left when _playerVisible || ctrl: _session.SeekRelative(-10_000); break;
            case Key.Up when _playerVisible: _volume.Value = Math.Min(100, _volume.Value + 5); break;
            case Key.Down when _playerVisible: _volume.Value = Math.Max(0, _volume.Value - 5); break;
            case Key.V when ctrl: _ = PasteYouTubeAsync(); break;
            case Key.N: _session.Next(); break;
            case Key.B: _session.Previous(); break;
            case Key.M: ToggleMute(); break;
            case Key.V when _ptt.IsChecked == true:
                if (!_pttHeld) { _pttHeld = true; UpdateMic(); }
                break;
            default: handled = false; break;
        }
        if (handled) { e.Handled = true; PokeOverlay(); }
    }

    private void OnKeyUpTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && _pttHeld) { _pttHeld = false; UpdateMic(); }
    }

    // ═══════════════════════ Yardımcılar ═══════════════════════

    private void Ui(Action a)
    {
        if (_closing) return;
        Dispatcher.UIThread.Post(() => { if (!_closing) { try { a(); } catch (Exception ex) { AppLog.Crash(ex); } } });
    }

    private void SaveSettings()
    {
        try { _store.Save(_settings); } catch (Exception ex) { AppendSystem("Ayarlar kaydedilemedi: " + ex.Message); }
    }

    private async Task OnOpenedAsync()
    {
        _ = CheckForUpdatesAsync();
        if (_opts.LanHostPort is int port) StartLanHost(port);
        else if (_opts.LanJoin != null) await JoinLanAsync(_opts.LanJoin);
        else if (_opts.ConnectLobby is ulong lobby && SteamService.IsInitialized) await JoinSteamLobbyAsync(lobby);

        if (_opts.PlayUrl != null)
            _session.Load(new MediaRef { Url = _opts.PlayUrl, Title = Path.GetFileName(_opts.PlayUrl.Split('?')[0]), Kind = MediaKind.Movie });

        if (_settings.Profiles.Count == 0)
        {
            AppendSystem("Hoş geldin! Sağ üstten IPTV bilgilerini (Xtream Codes veya M3U) ekle, sonra bir oda kur ya da koda katıl.");
            if (_opts.AutomationPort == null) OpenProfiles();
        }
        else await LoadSelectedProfileAsync();
    }

    private void OnClosing()
    {
        if (_closing) return;
        _closing = true;
        foreach (var t in _timers) t.Stop();
        SaveSettings();
        _automation?.Dispose();
        try { _session.Dispose(); } catch { }
        try { _transport.Dispose(); } catch { }
        StopCamera(notify: false);
        _micTest?.Dispose();
        _voice?.Dispose();
        _player.Dispose();
        _sink.Dispose();
    }
}
