using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.UI;

public sealed partial class MainWindow
{
    private Grid _playerView = null!;
    private bool _playerVisible;
    private Image _videoImage = null!;
    private Panel _overlay = null!;
    private TextBlock _pTitle = null!, _pSub = null!, _pTime = null!, _pLen = null!, _pStatus = null!, _pAction = null!, _pRoomChip = null!;
    private Border _pRoomChipBorder = null!, _pActionBorder = null!;
    private Slider _seek = null!;
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, Width = 110, VerticalAlignment = VerticalAlignment.Center };
    private Button _btnPlay = null!, _btnPrev = null!, _btnNext = null!, _btnBack10 = null!, _btnFwd10 = null!, _btnStop = null!, _btnMute = null!, _btnFull = null!, _btnNextEp = null!;
    private PathIcon _bigPlay = null!;
    private Border _bigPlayBorder = null!;
    private bool _seekDragging;
    private DateTime _lastPoke = DateTime.UtcNow;
    private bool _overlayShown = true;
    private string _nowPlayingText = "";
    private DateTime _actionShownAt = DateTime.MinValue;

    private Control BuildPlayerView()
    {
        _playerView = new Grid { Background = Brushes.Black, IsVisible = false, ClipToBounds = true };
        _videoImage = _surface.CreateView(Stretch.Uniform);
        _playerView.Children.Add(_videoImage);

        // Tıklama katmanı: tek tık = oynat/duraklat, çift tık = tam ekran
        var clickLayer = new Border { Background = Brushes.Transparent };
        // Tek tık çift tıkın parçası olabilir: odaya iki kez duraklat/oynat gitmesin diye kısa bekle
        IDisposable? singleTap = null;
        clickLayer.Tapped += (_, _) =>
        {
            PokeOverlay();
            singleTap?.Dispose();
            singleTap = DispatcherTimer.RunOnce(() => _session.TogglePause(), TimeSpan.FromMilliseconds(280));
        };
        clickLayer.DoubleTapped += (_, _) => { singleTap?.Dispose(); ToggleFullscreen(); };
        _playerView.Children.Add(clickLayer);

        // Ortadaki büyük oynat simgesi (duraklatıldığında) ve durum
        _bigPlay = Skin.Icon(Skin.Icons.Play, 54, Brushes.White);
        _bigPlayBorder = new Border
        {
            Width = 110, Height = 110, CornerRadius = new CornerRadius(55), Background = new SolidColorBrush(Color.Parse("#99000000")),
            Child = _bigPlay, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, IsVisible = false,
        };
        _playerView.Children.Add(_bigPlayBorder);
        _pStatus = new TextBlock { FontSize = 16, Foreground = Skin.Text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 170, 0, 0), IsHitTestVisible = false };
        _playerView.Children.Add(_pStatus);

        // "Ayşe durdurdu" gibi oda eylemleri
        _pAction = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
        _pActionBorder = new Border
        {
            Child = _pAction, Background = new SolidColorBrush(Color.Parse("#CC000000")), CornerRadius = new CornerRadius(20), Padding = new Thickness(16, 8),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 96, 0, 0), IsVisible = false, IsHitTestVisible = false,
        };
        _playerView.Children.Add(_pActionBorder);

        _overlay = new Panel { Transitions = new Transitions { new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(250) } } };
        _overlay.Children.Add(BuildPlayerTop());
        _overlay.Children.Add(BuildPlayerBottom());
        _playerView.Children.Add(_overlay);

        _playerView.PointerMoved += (_, _) => PokeOverlay();
        _playerView.PointerPressed += (_, _) => PokeOverlay();
        return _playerView;
    }

    private Control BuildPlayerTop()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(20, 16, 20, 0) };
        var back = Skin.IconButton(Skin.Icons.Back, "Geri (Esc)", ShowBrowse, 30);
        grid.Children.Add(back);
        var t = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        _pTitle = new TextBlock { FontSize = 22, FontWeight = FontWeight.Bold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White };
        _pSub = new TextBlock { FontSize = 13, Foreground = Skin.Muted, TextTrimming = TextTrimming.CharacterEllipsis };
        t.Children.Add(_pTitle); t.Children.Add(_pSub);
        Grid.SetColumn(t, 1); grid.Children.Add(t);

        _pRoomChip = new TextBlock { FontSize = 14, FontWeight = FontWeight.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        chipContent.Children.Add(Skin.Icon(Skin.Icons.Group, 18, Brushes.White));
        chipContent.Children.Add(_pRoomChip);
        _pRoomChipBorder = new Border { Child = chipContent, Background = new SolidColorBrush(Color.Parse("#CCE50914")), CornerRadius = new CornerRadius(18), Padding = new Thickness(14, 7), Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center };
        _pRoomChipBorder.Tapped += (_, _) => SetPartyOpen(!_partyOpen);
        ToolTip.SetTip(_pRoomChipBorder, "Oda panelini aç/kapat (sohbet, kod, izleyenler)");
        Grid.SetColumn(_pRoomChipBorder, 2); grid.Children.Add(_pRoomChipBorder);

        return new Border { Child = grid, Height = 130, VerticalAlignment = VerticalAlignment.Top, Background = Skin.VGradient("#D9000000", "#00000000") };
    }

    private Control BuildPlayerBottom()
    {
        var root = new StackPanel { Spacing = 4, Margin = new Thickness(24, 0, 24, 14), VerticalAlignment = VerticalAlignment.Bottom };

        // Konum çubuğu
        var seekRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        _pTime = new TextBlock { FontSize = 13, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, MinWidth = 64, FontFamily = Skin.Mono };
        _pLen = new TextBlock { FontSize = 13, Foreground = Skin.Muted, VerticalAlignment = VerticalAlignment.Center, MinWidth = 64, TextAlignment = TextAlignment.Right, FontFamily = Skin.Mono };
        _seek = new Slider { Minimum = 0, Maximum = 1000, Classes = { "seek" }, IsSnapToTickEnabled = false, Margin = new Thickness(10, 0) };
        _seek.AddHandler(PointerPressedEvent, (_, _) => _seekDragging = true, RoutingStrategies.Tunnel, handledEventsToo: true);
        _seek.AddHandler(PointerReleasedEvent, (_, _) => CommitSeek(), RoutingStrategies.Tunnel, handledEventsToo: true);
        _seek.AddHandler(PointerCaptureLostEvent, (_, _) => { if (_seekDragging) CommitSeek(); }, RoutingStrategies.Bubble, handledEventsToo: true);
        seekRow.Children.Add(_pTime);
        Grid.SetColumn(_seek, 1); seekRow.Children.Add(_seek);
        Grid.SetColumn(_pLen, 2); seekRow.Children.Add(_pLen);
        root.Children.Add(seekRow);

        // Düğmeler
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _btnPlay = Skin.IconButton(Skin.Icons.Play, "Oynat / Duraklat (Boşluk)", () => _session.TogglePause(), 34);
        _btnBack10 = Skin.IconButton(Skin.Icons.Rewind, "10 sn geri (←)", () => _session.SeekRelative(-10_000), 28);
        _btnFwd10 = Skin.IconButton(Skin.Icons.Forward, "10 sn ileri (→)", () => _session.SeekRelative(10_000), 28);
        _btnStop = Skin.IconButton(Skin.Icons.Stop, "Durdur — herkes için kapatır", () => _session.Stop(), 28);
        _btnPrev = Skin.IconButton(Skin.Icons.Prev, "Önceki (B)", () => _session.Previous(), 28);
        _btnNext = Skin.IconButton(Skin.Icons.Next, "Sonraki (N)", () => _session.Next(), 28);
        _btnMute = Skin.IconButton(Skin.Icons.Volume, "Sesi kapat (M)", ToggleMute, 26);
        _volume.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            _player.Volume = (int)_volume.Value;
            _settings.Volume = (int)_volume.Value;
        };
        foreach (var c in new Control[] { _btnPlay, _btnBack10, _btnFwd10, _btnStop, _btnPrev, _btnNext, _btnMute, _volume }) left.Children.Add(c);
        row.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _btnNextEp = Skin.Btn("Sonraki bölüm", () => _session.Next(), "ghost", Skin.Icons.Next);
        _btnNextEp.IsVisible = false;
        var tracks = new Button { Content = Skin.Icon(Skin.Icons.Subtitles, 26), Classes = { "icon" } };
        ToolTip.SetTip(tracks, "Ses dili, altyazı, görüntü");
        // Menü her açılışta baştan kurulur: Avalonia 11.3'te Opening içinde Items değiştirmek açık menüye yansımıyor (boş menü)
        tracks.Click += (_, _) => OpenTracksMenu();
        _tracksButton = tracks;
        var party = Skin.IconButton(Skin.Icons.Chat, "Oda paneli: sohbet, kod, izleyenler", () => SetPartyOpen(!_partyOpen), 26);
        _btnFull = Skin.IconButton(Skin.Icons.Fullscreen, "Tam ekran (F)", ToggleFullscreen, 28);
        foreach (var c in new Control[] { _btnNextEp, tracks, party, _btnFull }) right.Children.Add(c);
        Grid.SetColumn(right, 2); row.Children.Add(right);
        root.Children.Add(row);

        var bg = new Border { Height = 190, VerticalAlignment = VerticalAlignment.Bottom, Background = Skin.VGradient("#00000000", "#E6000000"), IsHitTestVisible = false };
        var panel = new Panel { VerticalAlignment = VerticalAlignment.Bottom };
        panel.Children.Add(bg);
        panel.Children.Add(root);
        return panel;
    }

    private void CommitSeek()
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        var st = _session.State;
        if (st.Media != null && !st.Media.IsLive && _player.LengthMs > 0)
            _session.Seek((long)(_player.LengthMs * _seek.Value / 1000));
    }

    private MenuFlyout? _tracksFlyout;
    private Button? _tracksButton;
    internal MenuFlyout? TracksFlyoutForTests => _tracksFlyout;
    internal Button? TracksButtonForTests => _tracksButton;

    private void OpenTracksMenu()
    {
        if (_tracksButton == null) return;
        _tracksFlyout?.Hide();
        var f = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedRight };
        foreach (var item in BuildTracksItems()) f.Items.Add(item);
        f.Closed += (_, _) => PokeOverlay();
        _tracksFlyout = f;
        f.ShowAt(_tracksButton);
        PokeOverlay();
    }

    private List<MenuItem> BuildTracksItems()
    {
        var audio = new MenuItem { Header = "Ses dili" };
        var subs = new MenuItem { Header = "Altyazı" };
        try
        {
            var p = _player.Player;
            int curA = p.AudioTrack, curS = p.Spu;
            // YouTube: parçalar VLC'ye eklendiği sırada; adlarını ("Türkçe", "İngilizce (orijinal)") kullan
            var aLabels = _player.AudioLabels; var sLabels = _player.SubtitleLabels;
            var aDesc = p.AudioTrackDescription; var sDesc = p.SpuDescription;
            int ai = 0, si = 0;
            bool aMap = aLabels.Count > 0 && aDesc.Count(t => t.Id >= 0) == aLabels.Count;
            bool sMap = sLabels.Count > 0 && sDesc.Count(t => t.Id >= 0) == sLabels.Count;
            foreach (var t in aDesc)
            {
                var id = t.Id;
                var name = id >= 0 && aMap ? aLabels[ai++] : TrackName(t.Name, id, "Ses");
                audio.Items.Add(Mi((id == curA ? "✓  " : "     ") + name, () => SelectTrack(audio: true, id)));
            }
            foreach (var t in sDesc)
            {
                var id = t.Id;
                var name = id >= 0 && sMap ? sLabels[si++] : TrackName(t.Name, id, "Altyazı");
                subs.Items.Add(Mi((id == curS ? "✓  " : "     ") + name, () => SelectTrack(audio: false, id)));
            }
        }
        catch { }
        if (audio.Items.Count == 0) audio.Items.Add(new MenuItem { Header = "(yok)", IsEnabled = false });
        if (subs.Items.Count == 0) subs.Items.Add(new MenuItem { Header = "(yok)", IsEnabled = false });
        subs.Items.Add(new Separator());
        subs.Items.Add(Mi("Altyazı dosyası ekle…", () => _ = AddSubtitleFileAsync()));
        var view = new MenuItem { Header = "Görüntü" };
        foreach (var (name, s) in new[] { ("Sığdır", Stretch.Uniform), ("Ekranı doldur (kırp)", Stretch.UniformToFill), ("Uzat", Stretch.Fill) })
        {
            var stretch = s;
            view.Items.Add(Mi((_videoImage.Stretch == s ? "✓  " : "     ") + name, () => _videoImage.Stretch = stretch));
        }
        return new List<MenuItem> { audio, subs, view };
    }

    private static string TrackName(string? name, int id, string kind)
    {
        if (id < 0) return "Kapalı";
        if (string.IsNullOrWhiteSpace(name)) return $"{kind} {id}";
        // VLC: "Track 1 - [English]" → "Parça 1 - [English]"
        return name.StartsWith("Track ", StringComparison.Ordinal) ? "Parça " + name[6..] : name;
    }

    private void SelectTrack(bool audio, int id)
    {
        try
        {
            var p = _player.Player;
            if (!audio) _player.MarkSubtitlePicked();
            bool ok = audio ? p.SetAudioTrack(id) : p.SetSpu(id);
            if (!ok) ShowToast(audio ? "Ses dili değiştirilemedi" : "Altyazı değiştirilemedi", Skin.Red, 2500);
        }
        catch (Exception ex) { ShowToast("Parça seçilemedi: " + ex.Message, Skin.Red, 3000); }
    }

    private async Task AddSubtitleFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Altyazı dosyası seç", AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Altyazı") { Patterns = new[] { "*.srt", "*.ass", "*.ssa", "*.vtt", "*.sub" } }, FilePickerFileTypes.All }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path != null) _player.Player.AddSlave(LibVLCSharp.Shared.MediaSlaveType.Subtitle, new Uri(path).AbsoluteUri, true);
    }

    // ═══════════════════════ Görünüm geçişleri ═══════════════════════

    private void ShowPlayer()
    {
        if (_playerVisible) return;
        _playerVisible = true;
        _playerView.IsVisible = true;
        _pageHost.IsVisible = false;
        _mini.IsVisible = false;
        _nav.IsVisible = false;
        PokeOverlay();
    }

    private void ShowBrowse()
    {
        if (!_playerVisible) return;
        _playerVisible = false;
        if (WindowState == WindowState.FullScreen) ToggleFullscreen();
        _playerView.IsVisible = false;
        _pageHost.IsVisible = true;
        _nav.IsVisible = true;
        Cursor = Cursor.Default;
        UpdatePlaybackUi();
    }

    private WindowState _stateBeforeFull = WindowState.Normal;

    private void ToggleFullscreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _stateBeforeFull == WindowState.FullScreen ? WindowState.Normal : _stateBeforeFull;
            _btnFull.Content = Skin.Icon(Skin.Icons.Fullscreen, 28);
        }
        else
        {
            _stateBeforeFull = WindowState;
            if (!_playerVisible && _session.State.Media != null && !_session.State.Stopped) ShowPlayer();
            WindowState = WindowState.FullScreen;
            _btnFull.Content = Skin.Icon(Skin.Icons.FullscreenExit, 28);
        }
    }

    private void ToggleMute()
    {
        _player.Mute = !_player.Mute;
        _btnMute.Content = Skin.Icon(_player.Mute ? Skin.Icons.Mute : Skin.Icons.Volume, 26);
    }

    private void PokeOverlay()
    {
        _lastPoke = DateTime.UtcNow;
        if (!_overlayShown)
        {
            _overlayShown = true;
            _overlay.Opacity = 1;
            _overlay.IsHitTestVisible = true;
            Cursor = Cursor.Default;
        }
    }

    private void UpdateOverlayAutoHide()
    {
        if (!_playerVisible) return;
        var s = _session.State;
        bool playing = s.Playing && s.Media != null && !s.Stopped;
        bool hide = playing && !_seekDragging && !ModalOpen && !(_tracksFlyout?.IsOpen ?? false) && (DateTime.UtcNow - _lastPoke).TotalSeconds > 3.2;
        if (hide && _overlayShown)
        {
            _overlayShown = false;
            _overlay.Opacity = 0;
            _overlay.IsHitTestVisible = false;
            Cursor = new Cursor(StandardCursorType.None);
        }
        else if (!playing && !_overlayShown) PokeOverlay();
        if (_pActionBorder.IsVisible && (DateTime.UtcNow - _actionShownAt).TotalSeconds > 3.5) _pActionBorder.IsVisible = false;
    }

    private void ShowAction(string text)
    {
        _pAction.Text = text;
        _pActionBorder.IsVisible = true;
        _actionShownAt = DateTime.UtcNow;
        if (!_playerVisible) ShowToast(text, Skin.Red, 3000);
    }

    // ═══════════════════════ Durum → arayüz ═══════════════════════

    private long _lastSeqSeen = -1;

    private void OnStateChanged(PlaybackState s)
    {
        if (_hostOnly.IsChecked != s.HostOnly) _hostOnly.IsChecked = s.HostOnly;
        bool remote = !string.IsNullOrEmpty(s.LastActionBy) && s.LastActionBy != _transport.LocalName && _transport is not LocalTransport;
        if (s.Seq != _lastSeqSeen)
        {
            _lastSeqSeen = s.Seq;
            if (remote)
            {
                var verb = s.LastAction switch
                {
                    Cmd.Play => "devam ettirdi", Cmd.Pause => "duraklattı", Cmd.Seek => "sardı",
                    Cmd.Stop => "kapattı", Cmd.Load => "yeni yayın açtı", Cmd.Next => "sonrakine geçti", Cmd.Prev => "öncekine geçti", _ => null
                };
                if (verb != null) ShowAction($"{s.LastActionBy} {verb}");
            }
            // Biri yeni yayın açınca herkesin oynatıcısı açılır; durdurulunca taramaya dönülür
            if (s.LastAction is Cmd.Load or Cmd.Next or Cmd.Prev && s.Media != null && !s.Stopped) ShowPlayer();
            if (s.Stopped && _playerVisible && s.LastAction == Cmd.Stop) { ShowBrowse(); _surface.Clear(); }
        }
        UpdatePlaybackUi();
    }

    private void UpdatePlaybackUi()
    {
        var s = _session.State;
        bool hasMedia = s.Media != null && !s.Stopped;
        bool locked = s.HostOnly && !_session.IsAuthority;
        _btnPlay.Content = Skin.Icon(s.Playing && hasMedia ? Skin.Icons.Pause : Skin.Icons.Play, 34);
        _miniPlay.Content = Skin.Icon(s.Playing && hasMedia ? Skin.Icons.Pause : Skin.Icons.Play, 26);
        _btnNext.IsEnabled = !locked && s.QueueIndex + 1 < s.QueueCount;
        _btnPrev.IsEnabled = !locked && s.QueueIndex > 0;
        foreach (var b in new[] { _btnPlay, _btnStop, _btnBack10, _btnFwd10 }) b.IsEnabled = !locked;
        bool live = s.Media is { IsLive: true };
        _btnBack10.IsVisible = _btnFwd10.IsVisible = !live;
        _seek.IsEnabled = !locked && hasMedia && !live;
        _btnNextEp.IsVisible = !locked && s.Media?.Kind == Iptv.MediaKind.Episode && s.NextTitle != null;

        // Oda çipi
        bool solo = _transport is LocalTransport;
        _pRoomChipBorder.IsVisible = !solo;
        if (!solo) _pRoomChip.Text = $"ODA {RoomCode.Pretty(_transport.SessionCode)} · {_transport.Members.Count}";

        _mini.IsVisible = hasMedia && !_playerVisible;
        if (!hasMedia)
        {
            _nowPlayingText = s.Media == null ? "Bir kanal, film ya da bölüm seç" : $"■ Durduruldu — {s.Media.Title}";
            _pTitle.Text = s.Media?.Title ?? "";
            _pSub.Text = s.Media == null ? "" : "Durduruldu";
            _pTime.Text = ""; _pLen.Text = "";
            _bigPlayBorder.IsVisible = false;
            _pStatus.Text = "";
            if (!_seekDragging) _seek.Value = 0;
            return;
        }
        var status = _player.Status switch
        {
            PlayerStatus.Opening or PlayerStatus.Buffering => " (yükleniyor...)",
            PlayerStatus.Error => " (hata — yeniden deneniyor)",
            _ => ""
        };
        _nowPlayingText = $"{(live ? "🔴 " : "")}{s.Media!.Title}{status}{(s.NextTitle != null ? $"   ·   Sıradaki: {s.NextTitle}" : "")}";
        _pTitle.Text = s.Media.Title;
        _pSub.Text = (live ? "● CANLI" : s.Media.Kind == Iptv.MediaKind.Episode && s.Media.Season > 0 ? $"Sezon {s.Media.Season} · Bölüm {s.Media.Episode}" : "Film")
                     + (s.NextTitle != null ? $"   ·   Sıradaki: {s.NextTitle}" : "")
                     + (locked ? "   ·   🔒 Kontrol oda sahibinde" : "");
        _miniTitle.Text = s.Media.Title;
        _miniSub.Text = (s.Playing ? "Oynatılıyor" : "Duraklatıldı") + (solo ? "" : $" · Oda {RoomCode.Pretty(_transport.SessionCode)}");
        _pStatus.Text = _player.Status switch
        {
            PlayerStatus.Opening or PlayerStatus.Buffering => "Yükleniyor…",
            PlayerStatus.Error => "Yayın açılamadı — yeniden deneniyor…",
            _ => ""
        };
        _bigPlayBorder.IsVisible = !s.Playing && _player.Status is not (PlayerStatus.Opening or PlayerStatus.Buffering);
        if (live)
        {
            _pTime.Text = "● CANLI"; _pTime.Foreground = Skin.Red; _pLen.Text = "";
            if (!_seekDragging) _seek.Value = 1000;
        }
        else
        {
            _pTime.Foreground = Brushes.White;
            long pos = _player.PositionMs, len = _player.LengthMs;
            _pTime.Text = Skin.Time(pos);
            _pLen.Text = len > 0 ? "-" + Skin.Time(Math.Max(0, len - pos)) : "";
            if (!_seekDragging && len > 0) _seek.Value = Math.Clamp(pos * 1000.0 / len, 0, 1000);
        }
    }
}
