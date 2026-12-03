using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Steamworks;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Voice;

namespace SteamWatchTogether.UI;

public sealed partial class MainWindow
{
    private Border _party = null!;
    private bool _partyOpen;

    // Tek başına (oda yok)
    private StackPanel _soloSection = null!;
    private TextBlock _steamLine = null!;
    private Ellipse _steamDot = null!;
    private Button _btnSteamRetry = null!, _btnCreateRoom = null!, _btnJoin = null!;
    private readonly TextBox _joinBox = new()
    {
        Watermark = "ODA KODU", FontSize = 22, FontWeight = FontWeight.Bold, MaxLength = 24,
        HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(10, 10),
    };

    // Odadayken
    private StackPanel _roomSection = null!;
    private SelectableTextBlock _bigCode = null!;
    private TextBlock _roomInfo = null!, _membersHeader = null!, _voiceStatus = null!;
    private Button _btnInvite = null!;
    private readonly StackPanel _members = new() { Spacing = 6 };
    private readonly ToggleButton _mic = new() { Classes = { "icon" } };
    private readonly ToggleButton _ptt = new() { Content = "Bas-konuş (V)", Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(18) };
    private readonly ToggleButton _deafen = new() { Classes = { "icon" } };
    private readonly CheckBox _hostOnly = new() { Content = "Kontrol yalnızca oda sahibinde" };
    private readonly CheckBox _autoNext = new() { Content = "Bölüm bitince sonrakine geç", IsChecked = true };

    // Sohbet
    private readonly StackPanel _chat = new() { Spacing = 8, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ScrollViewer _chatScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBox _chatInput = new() { Watermark = "Mesaj yaz…", FontSize = 13 };

    private Control BuildPartyPanel()
    {
        // ── Tek başına ──
        _soloSection = new StackPanel { Spacing = 14 };
        _soloSection.Children.Add(new TextBlock { Text = "Birlikte İzle", FontSize = 24, FontWeight = FontWeight.Black });
        _soloSection.Children.Add(Skin.T("Bir oda kur, ekranda çıkan kodu söyle. Karşı taraf kodu yazınca aynı odaya düşersiniz; her şey senkron oynar.", 13, Skin.Muted, wrap: true));

        var steamRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _steamDot = Skin.Dot(Skin.Bad, 9);
        _steamLine = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 280 };
        steamRow.Children.Add(_steamDot); steamRow.Children.Add(_steamLine);
        _btnSteamRetry = Skin.Btn("Steam'e bağlan", RetrySteam, "ghost");
        var steamCard = new Border { Background = Skin.Card, CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12) };
        var steamStack = new StackPanel { Spacing = 10 };
        steamStack.Children.Add(steamRow); steamStack.Children.Add(_btnSteamRetry);
        steamCard.Child = steamStack;
        _soloSection.Children.Add(steamCard);

        _btnCreateRoom = Skin.Btn("Oda Kur", () => _ = CreateLobbyAsync(), "primary", Skin.Icons.Plus);
        _btnCreateRoom.HorizontalAlignment = HorizontalAlignment.Stretch;
        _btnCreateRoom.HorizontalContentAlignment = HorizontalAlignment.Center;
        _btnCreateRoom.FontSize = 16; _btnCreateRoom.Padding = new Thickness(16, 13);
        _soloSection.Children.Add(_btnCreateRoom);

        var or = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), Margin = new Thickness(0, 4) };
        or.Children.Add(new Border { Height = 1, Background = Skin.Line, VerticalAlignment = VerticalAlignment.Center });
        var orText = new TextBlock { Text = "veya koda katıl", FontSize = 12, Foreground = Skin.Dim, Margin = new Thickness(10, 0) };
        Grid.SetColumn(orText, 1); or.Children.Add(orText);
        var line2 = new Border { Height = 1, Background = Skin.Line, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(line2, 2); or.Children.Add(line2);
        _soloSection.Children.Add(or);

        _joinBox.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = JoinByInputAsync(); } }, RoutingStrategies.Tunnel);
        _joinBox.TextChanged += (_, _) =>
        {
            var t = _joinBox.Text ?? "";
            var up = t.ToUpperInvariant().Replace('İ', 'I');
            if (up != t && !t.Contains(':') && !t.Contains('.')) { var caret = _joinBox.CaretIndex; _joinBox.Text = up; _joinBox.CaretIndex = caret; }
        };
        _soloSection.Children.Add(_joinBox);
        _btnJoin = Skin.Btn("Odaya Katıl", () => _ = JoinByInputAsync(), "ghost", Skin.Icons.Group);
        _btnJoin.HorizontalAlignment = HorizontalAlignment.Stretch;
        _btnJoin.HorizontalContentAlignment = HorizontalAlignment.Center;
        _soloSection.Children.Add(_btnJoin);

        var adv = new StackPanel { Spacing = 10 };
        adv.Children.Add(Skin.T("Steam yoksa aynı ağda (ya da port yönlendirme ile) doğrudan bağlanabilirsiniz. Katılmak için yukarıdaki kutuya ip:port yaz (ör. 192.168.1.20:27515).", 12, Skin.Muted, wrap: true));
        adv.Children.Add(Skin.Btn("LAN sunucusu başlat (port 27515)", () => StartLanHost(27515), "ghost"));
        _soloSection.Children.Add(new Expander { Header = "Gelişmiş: LAN / IP ile bağlan", Content = adv, HorizontalAlignment = HorizontalAlignment.Stretch });

        // ── Odadayken ──
        _roomSection = new StackPanel { Spacing = 14, IsVisible = false };
        var codeCard = new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(18, 16),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#B20710"), 0), new GradientStop(Color.Parse("#5A0408"), 1) }
            },
            BoxShadow = BoxShadows.Parse("0 10 30 0 #66E50914"),
        };
        var codeStack = new StackPanel { Spacing = 6 };
        codeStack.Children.Add(new TextBlock { Text = "ODA KODU", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#FFD6D6")), LetterSpacing = 2 });
        _bigCode = new SelectableTextBlock { FontSize = 40, FontWeight = FontWeight.Black, Foreground = Brushes.White, LetterSpacing = 3, TextWrapping = TextWrapping.Wrap };
        codeStack.Children.Add(_bigCode);
        codeStack.Children.Add(new TextBlock { Text = "Bu kodu söyle; karşı taraf “Odaya Katıl” kutusuna yazsın.", FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#FFD6D6")), TextWrapping = TextWrapping.Wrap });
        var codeBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        codeBtns.Children.Add(Skin.Btn("Kopyala", () => _ = CopyCodeAsync(), "ghost", Skin.Icons.Copy));
        _btnInvite = Skin.Btn("Davet et", () => _ = InviteFriendsAsync(), "ghost", Skin.Icons.Invite);
        codeBtns.Children.Add(_btnInvite);
        codeStack.Children.Add(codeBtns);
        codeCard.Child = codeStack;
        _roomSection.Children.Add(codeCard);

        var infoRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _roomInfo = new TextBlock { FontSize = 12, Foreground = Skin.Muted, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        infoRow.Children.Add(_roomInfo);
        var leave = Skin.Btn("Ayrıl", LeaveSession, "ghost", Skin.Icons.Leave);
        leave.Padding = new Thickness(12, 7);
        Grid.SetColumn(leave, 1); infoRow.Children.Add(leave);
        _roomSection.Children.Add(infoRow);

        _membersHeader = new TextBlock { FontSize = 13, FontWeight = FontWeight.Bold, Foreground = Skin.Muted };
        _roomSection.Children.Add(_membersHeader);
        _roomSection.Children.Add(_members);

        var voice = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _mic.Content = Skin.Icon(Skin.Icons.MicOff, 20);
        ToolTip.SetTip(_mic, "Mikrofon (açık mikrofon)");
        _mic.IsCheckedChanged += (_, _) => { if (_mic.IsChecked == true) _ptt.IsChecked = false; _mic.Content = Skin.Icon(_mic.IsChecked == true ? Skin.Icons.Mic : Skin.Icons.MicOff, 20); UpdateMic(); };
        _ptt.IsCheckedChanged += (_, _) => { if (_ptt.IsChecked == true) _mic.IsChecked = false; UpdateMic(); };
        _deafen.Content = Skin.Icon(Skin.Icons.Headphones, 20);
        ToolTip.SetTip(_deafen, "Gelen sesleri kapat");
        _deafen.IsCheckedChanged += (_, _) => { if (_voice != null) _voice.Deafened = _deafen.IsChecked == true; };
        voice.Children.Add(_mic); voice.Children.Add(_ptt); voice.Children.Add(_deafen);
        _btnCamRoom.Content = Skin.Icon(Skin.Icons.CameraOff, 20);
        ToolTip.SetTip(_btnCamRoom, "Kamera");
        _btnCamRoom.Click += (_, _) => _ = ToggleCameraAsync();
        voice.Children.Add(_btnCamRoom);
        var devices = Skin.IconButton(Skin.Icons.Cog, "Mikrofon, hoparlör ve kamera seçimi", () => _ = OpenDeviceSettingsAsync(), 20);
        voice.Children.Add(devices);
        _roomSection.Children.Add(voice);
        _voiceStatus = new TextBlock { FontSize = 11, Foreground = Skin.Dim, TextWrapping = TextWrapping.Wrap };
        _roomSection.Children.Add(_voiceStatus);

        _hostOnly.IsCheckedChanged += (_, _) => { if (_session.IsAuthority && _session.State.HostOnly != (_hostOnly.IsChecked == true)) _session.SetHostOnly(_hostOnly.IsChecked == true); };
        _autoNext.IsCheckedChanged += (_, _) => { _session.AutoNext = _autoNext.IsChecked == true; _settings.AutoNextEpisode = _autoNext.IsChecked == true; };
        var opts = new StackPanel { Spacing = 0 };
        opts.Children.Add(_hostOnly); opts.Children.Add(_autoNext);
        _roomSection.Children.Add(opts);

        // ── Sohbet ──
        var chatHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 6, 0, 8) };
        var chatTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        chatTitle.Children.Add(Skin.Icon(Skin.Icons.Chat, 16, Skin.Muted));
        chatTitle.Children.Add(new TextBlock { Text = "SOHBET", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Skin.Muted, LetterSpacing = 1.5, VerticalAlignment = VerticalAlignment.Center });
        chatHeader.Children.Add(chatTitle);
        var chatTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        _btnCam.Content = BuildCamButtonContent(false);
        ToolTip.SetTip(_btnCam, "Kameranı aç / kapat");
        _btnCam.Click += (_, _) => _ = ToggleCameraAsync();
        chatTools.Children.Add(_btnCam);
        var gear = Skin.IconButton(Skin.Icons.Cog, "Mikrofon, hoparlör ve kamera seçimi", () => _ = OpenDeviceSettingsAsync(), 18);
        chatTools.Children.Add(gear);
        Grid.SetColumn(chatTools, 1); chatHeader.Children.Add(chatTools);
        _chatScroll.Content = _chat;
        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        inputRow.Children.Add(_chatInput);
        var send = Skin.IconButton(Skin.Icons.Send, "Gönder (Enter)", SendChat, 20);
        send.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(send, 1); inputRow.Children.Add(send);
        _chatInput.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; SendChat(); } }, RoutingStrategies.Tunnel);

        var top = new StackPanel { Spacing = 0 };
        top.Children.Add(_soloSection);
        top.Children.Add(_roomSection);
        top.Children.Add(BuildYouTubeCard());
        var topScroll = _partyTopScroll = new ScrollViewer { Content = top, MaxHeight = 400, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 8, 0) };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 12) };
        var headTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        headTitle.Children.Add(Skin.Icon(Skin.Icons.Group, 18, Skin.Red));
        headTitle.Children.Add(new TextBlock { Text = "ODA", FontSize = 13, FontWeight = FontWeight.Bold, LetterSpacing = 2, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(headTitle);
        var close = Skin.IconButton(Skin.Icons.Close, "Paneli gizle", () => SetPartyOpen(false), 16);
        Grid.SetColumn(close, 1); head.Children.Add(close);

        var dock = new DockPanel { Margin = new Thickness(20, 16, 14, 16) };
        DockPanel.SetDock(head, Dock.Top); dock.Children.Add(head);
        DockPanel.SetDock(topScroll, Dock.Top); dock.Children.Add(topScroll);
        DockPanel.SetDock(chatHeader, Dock.Top); dock.Children.Add(chatHeader);
        DockPanel.SetDock(_camGrid, Dock.Top); dock.Children.Add(_camGrid);
        DockPanel.SetDock(inputRow, Dock.Bottom); dock.Children.Add(inputRow);
        dock.Children.Add(_chatScroll);

        _party = new Border { Width = 370, Background = Skin.Panel, BorderBrush = Skin.Line, BorderThickness = new Thickness(1, 0, 0, 0), Child = dock };
        _party.SizeChanged += (_, _) => FitPartyLayout();
        return _party;
    }

    private ScrollViewer _partyTopScroll = null!;

    /// <summary>Üst bölüm (oda/kod/ses) panelin en fazla yarısını kaplasın; kalan yer kameralar ve sohbet için.</summary>
    private void FitPartyLayout()
    {
        if (_partyTopScroll == null || _party == null) return;
        double h = _party.Bounds.Height;
        if (h <= 0) return;
        double frac = _tiles.Count > 0 ? 0.36 : 0.52;
        _partyTopScroll.MaxHeight = Math.Max(200, h * frac);
        if (_camGridBorder?.Child is ScrollViewer sv) sv.MaxHeight = Math.Max(130, h * 0.34);
    }

    private void SetPartyOpen(bool open)
    {
        _partyOpen = open;
        _party.IsVisible = open;
        UpdateRoomPill();
    }

    private void UpdateRoomPill()
    {
        bool solo = _transport is null or LocalTransport;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (solo)
        {
            sp.Children.Add(Skin.Icon(Skin.Icons.Group, 18, Brushes.White));
            sp.Children.Add(new TextBlock { Text = "Birlikte İzle", FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            _roomPill.Background = Skin.Red;
        }
        else
        {
            sp.Children.Add(Skin.Dot(Brushes.White, 8));
            sp.Children.Add(new TextBlock { Text = "ODA", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#FFD6D6")), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = RoomCode.Pretty(_transport!.SessionCode), FontWeight = FontWeight.Black, FontSize = 16, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = $"· {_transport.Members.Count} kişi", FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#FFD6D6")), VerticalAlignment = VerticalAlignment.Center });
            _roomPill.Background = new SolidColorBrush(Color.Parse("#B20710"));
        }
        _roomPill.Content = sp;
        _roomPill.Foreground = Brushes.White;
        ToolTip.SetTip(_roomPill, solo ? "Oda kur ya da koda katıl" : "Oda panelini aç/kapat");
    }

    // ═══════════════════════ Oturum yönetimi ═══════════════════════

    private string DisplayName => SteamService.IsInitialized ? SteamService.LocalName
        : (!string.IsNullOrWhiteSpace(_settings.DisplayName) ? _settings.DisplayName! : Environment.UserName);

    private void StartSolo(PlaybackState? keep = null, IReadOnlyList<MediaRef>? queue = null)
        => SwitchTransport(new LocalTransport(DisplayName), keep, queue);

    private void SwitchTransport(ISyncTransport t, PlaybackState? keep = null, IReadOnlyList<MediaRef>? queue = null)
    {
        if (_session != null)
        {
            _session.Dispose();
            _transport.Dispose();
        }
        StopCamera(notify: false);
        ClearCameraTiles();
        _voice?.Dispose();
        _voice = null;

        _transport = t;
        _session = new SyncSession(t, _player) { AutoNext = _autoNext.IsChecked == true };
        _session.StateChanged += s => Ui(() => OnStateChanged(s));
        _session.ChatReceived += (n, txt) => Ui(() => AppendChat(n, txt));
        _session.SystemMessage += s => Ui(() => AppendSystem(s));
        t.Disconnected += reason => Ui(() =>
        {
            AppendSystem(reason);
            ShowToast(reason, Skin.Warn);
            if (ReferenceEquals(_transport, t)) StartSolo(_session.State, _session.Queue);
        });
        if (keep != null && t.IsAuthority) _session.Adopt(keep, queue ?? Array.Empty<MediaRef>());

        if (t is IMediaChannel media)
        {
            try
            {
                _voice = new MediaChat(media, _settings.MicDevice, _settings.SpeakerDevice)
                {
                    Deafened = _deafen.IsChecked == true,
                    VoiceThreshold = _settings.VoiceThreshold,
                };
                _voice.Notice += s => AppendSystem(s);
                _voice.VideoFrame += OnRemoteVideo;
                _voice.VideoStopped += RemoveCameraTile;
                if (_voice.OutputError != null) AppendSystem("Ses çıkışı açılamadı: " + _voice.OutputError);
                UpdateMic();
            }
            catch (Exception ex) { AppendSystem("Sesli/görüntülü sohbet başlatılamadı: " + ex.Message); }
        }
        UpdateSessionUi();
        RefreshMembers();
    }

    private void HookSteamCallbacks()
    {
        SteamFriends.OnGameLobbyJoinRequested += (lobby, _) => Ui(() => JoinSteamLobbyAsync(lobby.Id.Value));
        SteamMatchmaking.OnLobbyInvite += (friend, lobby) =>
        {
            if (_transport is SteamLobbyTransport cur && cur.Lobby.Id == lobby.Id) return;
            var name = friend.Name;
            Ui(async () =>
            {
                if (await ConfirmAsync("Davet", $"{name} seni birlikte izlemeye davet etti. Katılmak ister misin?", "Katıl", "Şimdi değil"))
                    await JoinSteamLobbyAsync(lobby.Id.Value);
            });
        };
    }

    private void RetrySteam()
    {
        if (SteamService.TryInit())
        {
            HookSteamCallbacks();
            AppendSystem($"Steam'e bağlandı: {SteamService.LocalName}");
            ShowToast($"Steam'e bağlandı: {SteamService.LocalName}", Skin.Good);
            if (_transport is LocalTransport) StartSolo(_session.State, _session.Queue);
        }
        else _ = InfoAsync("Steam'e bağlanılamadı", "1) Steam uygulamasının açık ve hesabına giriş yapılmış olduğundan emin ol.\n2) Sonra tekrar dene.\n\nAyrıntı: " + SteamService.InitError);
        UpdateSteamUi();
    }

    private async Task CreateLobbyAsync()
    {
        if (!SteamService.IsInitialized) { RetrySteam(); if (!SteamService.IsInitialized) return; }
        _btnCreateRoom.IsEnabled = false;
        try
        {
            var keep = _session.State; var q = _session.Queue;
            var t = await SteamLobbyTransport.CreateAsync();
            SwitchTransport(t, keep, q);
            SetPartyOpen(true);
            AppendSystem($"Oda kuruldu. Kod: {RoomCode.Pretty(t.RoomCode)} — bu kodu söyle, karşı taraf yazınca katılır.");
            ShowToast($"Oda kuruldu · Kod: {RoomCode.Pretty(t.RoomCode)}", Skin.Good, 6000);
        }
        catch (Exception ex) { AppendSystem("Oda kurulamadı: " + ex.Message); ShowToast("Oda kurulamadı: " + ex.Message, Skin.Bad); }
        finally { _btnCreateRoom.IsEnabled = true; UpdateSessionUi(); }
    }

    /// <summary>Kutudaki girdiye göre: 6 haneli oda kodu / Steam lobi ID → Steam, ip:port → LAN.</summary>
    private async Task JoinByInputAsync()
    {
        var raw = (_joinBox.Text ?? "").Trim();
        if (raw.Length == 0) { ShowToast("Önce oda kodunu yaz.", Skin.Warn); _joinBox.Focus(); return; }
        if (raw.Contains(':') || raw.Count(c => c == '.') >= 3) { await JoinLanAsync(raw); return; }
        if (!SteamService.IsInitialized) { RetrySteam(); if (!SteamService.IsInitialized) return; }
        _btnJoin.IsEnabled = false;
        try
        {
            AppendSystem($"'{RoomCode.Normalize(raw)}' kodlu oda aranıyor…");
            var t = await SteamLobbyTransport.JoinByCodeAsync(raw);
            if (_transport is SteamLobbyTransport cur && cur.LobbyId == t.LobbyId) { t.Dispose(); return; }
            SwitchTransport(t);
            _joinBox.Text = "";
            SetPartyOpen(true);
            var host = t.Members.FirstOrDefault(m => m.IsAuthority)?.Name;
            AppendSystem($"Odaya katıldın. Oda sahibi: {host}");
            ShowToast($"Odaya katıldın · {RoomCode.Pretty(t.RoomCode)}", Skin.Good);
        }
        catch (Exception ex) { AppendSystem("Katılınamadı: " + ex.Message); ShowToast(ex.Message, Skin.Bad, 6000); }
        finally { _btnJoin.IsEnabled = true; }
    }

    private async Task JoinSteamLobbyAsync(ulong id)
    {
        if (_transport is SteamLobbyTransport cur && cur.LobbyId == id) return;
        AppendSystem("Odaya katılınıyor…");
        try
        {
            var t = await SteamLobbyTransport.JoinAsync(id);
            SwitchTransport(t);
            SetPartyOpen(true);
            AppendSystem($"Odaya katıldın. Oda sahibi: {t.Members.FirstOrDefault(m => m.IsAuthority)?.Name}");
        }
        catch (Exception ex) { AppendSystem("Katılınamadı: " + ex.Message); ShowToast("Katılınamadı: " + ex.Message, Skin.Bad); }
    }

    private void StartLanHost(int port)
    {
        try
        {
            var keep = _session.State; var q = _session.Queue;
            var t = new TcpHostTransport(DisplayName, port, SynchronizationContext.Current);
            SwitchTransport(t, keep, q);
            SetPartyOpen(true);
            AppendSystem($"LAN sunucusu açık: {t.SessionCode} — arkadaşın bu adresi katıl kutusuna yazsın (aynı ağ ya da port yönlendirme).");
        }
        catch (Exception ex) { AppendSystem("LAN sunucusu açılamadı: " + ex.Message); ShowToast("LAN sunucusu açılamadı: " + ex.Message, Skin.Bad); }
    }

    private async Task JoinLanAsync(string addr)
    {
        try
        {
            _settings.LanLastAddress = addr; SaveSettings();
            var t = await TcpClientTransport.ConnectAsync(addr, DisplayName, SynchronizationContext.Current);
            SwitchTransport(t);
            SetPartyOpen(true);
            AppendSystem($"{addr} oturumuna bağlandın.");
        }
        catch (Exception ex) { AppendSystem("Bağlanılamadı: " + ex.Message); ShowToast("Bağlanılamadı: " + ex.Message, Skin.Bad); }
    }

    private void LeaveSession()
    {
        if (_transport is LocalTransport) return;
        AppendSystem("Odadan ayrıldın.");
        StartSolo(_session.State, _session.Queue);
    }

    private async Task CopyCodeAsync()
    {
        var code = _transport.SessionCode;
        if (string.IsNullOrEmpty(code)) return;
        try
        {
            if (Clipboard != null) await Clipboard.SetTextAsync(code);
            ShowToast($"Kopyalandı: {code}", Skin.Good, 2500);
        }
        catch { }
    }

    private async Task InviteFriendsAsync()
    {
        if (_transport is not SteamLobbyTransport st) return;
        List<Friend> friends;
        try { friends = SteamFriends.GetFriends().Where(f => f.IsOnline).OrderByDescending(f => f.IsPlayingThisGame).ThenBy(f => f.Name).ToList(); }
        catch { friends = new(); }
        var checks = new List<(CheckBox box, Friend f)>();
        var list = new StackPanel { Spacing = 4 };
        foreach (var f in friends)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(Skin.Avatar(f.Name, 26));
            row.Children.Add(new TextBlock { Text = f.Name + (f.IsPlayingThisGame ? "  · uygulamada" : ""), VerticalAlignment = VerticalAlignment.Center });
            var cb = new CheckBox { Content = row };
            checks.Add((cb, f));
            list.Children.Add(cb);
        }
        var sp = new StackPanel { Spacing = 14 };
        sp.Children.Add(Skin.T(friends.Count == 0 ? "Çevrimiçi Steam arkadaşın yok. Oda kodunu söylemen yeterli: " + RoomCode.Pretty(st.RoomCode)
            : "Davet gidecek arkadaşları seç. Uygulama onda açıksa davet doğrudan uygulamaya düşer; değilse oda kodunu söylemen yeterli.", 13, Skin.Muted, wrap: true));
        if (friends.Count > 0) sp.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360 });
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        btns.Children.Add(Skin.Btn("Steam penceresi", () => { try { SteamFriends.OpenGameInviteOverlay(st.Lobby.Id); } catch { } }));
        btns.Children.Add(Skin.Btn("Davet gönder", () =>
        {
            int n = checks.Count(c => c.box.IsChecked == true && st.InviteFriend(c.f.Id));
            AppendSystem($"{n} arkadaşa Steam daveti gönderildi.");
            ShowToast($"{n} davet gönderildi", Skin.Good);
            CloseModal(null);
        }, "primary"));
        sp.Children.Add(btns);
        await ShowModal(sp, 460, "Arkadaş davet et");
    }

    // ═══════════════════════ Sohbet ═══════════════════════

    private void SendChat()
    {
        var txt = (_chatInput.Text ?? "").Trim();
        _chatInput.Text = "";
        if (txt.Length == 0) return;
        if (_transport is LocalTransport) { AppendSystem("Sohbet için önce bir oda kur ya da koda katıl."); return; }
        _session.SendChat(txt);
    }

    private void AppendChat(string name, string text)
    {
        bool me = name == _transport.LocalName;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var av = Skin.Avatar(name, 28);
        av.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(av);
        var body = new StackPanel { Margin = new Thickness(10, 0, 0, 0), Spacing = 1 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        head.Children.Add(new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeight.Bold, Foreground = me ? Skin.Red : Skin.Text });
        head.Children.Add(new TextBlock { Text = DateTime.Now.ToString("HH:mm"), FontSize = 11, Foreground = Skin.Dim, VerticalAlignment = VerticalAlignment.Bottom });
        body.Children.Add(head);
        body.Children.Add(new SelectableTextBlock { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        AddYouTubeAction(body, text);
        Grid.SetColumn(body, 1); row.Children.Add(body);
        AddChatControl(row);
        _automation?.RecordChat(name, text);
        if (!me && (!_partyOpen || _playerVisible && !_overlayShown)) ShowToast($"{name}: {text}", Skin.AvatarBrush(name), 4500);
    }

    private void AppendSystem(string text)
    {
        AddChatControl(new TextBlock { Text = "• " + text, FontSize = 12, Foreground = Skin.Muted, TextWrapping = TextWrapping.Wrap });
    }

    private void AddChatControl(Control c)
    {
        _chat.Children.Add(c);
        while (_chat.Children.Count > 300) _chat.Children.RemoveAt(0);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _chatScroll.ScrollToEnd(), Avalonia.Threading.DispatcherPriority.Background);
    }

    // ═══════════════════════ Ses ═══════════════════════

    private void UpdateMic()
    {
        if (_voice == null) return;
        bool on = _mic.IsChecked == true || (_ptt.IsChecked == true && _pttHeld);
        try { _voice.SetTransmit(on, voiceActivated: _mic.IsChecked == true); } catch { }
        _voiceStatus.Text = on ? "🎙 Mikrofon açık — konuşabilirsin" : _ptt.IsChecked == true ? "Konuşmak için V tuşunu basılı tut" : "Mikrofon kapalı";
    }

    private void PumpVoice()
    {
        if (_voice == null) return;
        try { _voice.Pump(); } catch { }
    }

    // ═══════════════════════ Arayüz güncelleme ═══════════════════════

    private void UpdateSteamUi()
    {
        if (SteamService.IsInitialized)
        {
            _steamDot.Fill = Skin.Good;
            _steamLine.Text = $"Steam bağlı: {SteamService.LocalName}";
        }
        else
        {
            _steamDot.Fill = Skin.Bad;
            _steamLine.Text = "Steam bağlı değil — Steam'i açıp giriş yap, sonra bağlan.";
        }
        _btnSteamRetry.IsVisible = !SteamService.IsInitialized;
        UpdateSessionUi();
    }

    private void UpdateSessionUi()
    {
        if (_soloSection == null) return;
        bool solo = _transport is LocalTransport;
        _soloSection.IsVisible = solo;
        _roomSection.IsVisible = !solo;
        _btnCreateRoom.IsEnabled = SteamService.IsInitialized;
        ToolTip.SetTip(_btnCreateRoom, SteamService.IsInitialized ? "Steam üzerinden oda kur (Spacewar · AppID 480)" : "Önce Steam'e bağlan");
        _btnInvite.IsVisible = _transport is SteamLobbyTransport;
        _hostOnly.IsEnabled = !solo && _session.IsAuthority;
        _mic.IsEnabled = _ptt.IsEnabled = _deafen.IsEnabled = _btnCamRoom.IsEnabled = _btnCam.IsEnabled = _voice != null;
        _chatInput.IsEnabled = !solo;
        _chatInput.Watermark = solo ? "Sohbet oda kurulunca açılır" : "Mesaj yaz…";
        if (!solo)
        {
            _bigCode.Text = _transport is SteamLobbyTransport ? RoomCode.Pretty(_transport.SessionCode) : _transport.SessionCode;
            bool longCode = _transport.SessionCode.Length > 10;
            _bigCode.FontSize = longCode ? 20 : 40;
            _bigCode.LetterSpacing = longCode ? 0 : 3;
            _roomInfo.Text = (_transport is SteamLobbyTransport ? "Steam odası" : "LAN oturumu") + " · " +
                             (_session.IsAuthority ? "Oda sahibi sensin" : "Misafirsin — herkes kontrol edebilir");
            _voiceStatus.Text = _voice == null ? "Sesli sohbet başlatılamadı." : _voiceStatus.Text;
            if (_voice != null && string.IsNullOrEmpty(_voiceStatus.Text)) UpdateMic();
        }
        UpdateRoomPill();
    }

    private string _membersSig = "";

    private void RefreshMembers()
    {
        if (_transport == null) return;
        var rows = _transport.Members.Select(m =>
        {
            bool speaking = _voice != null && (m.Id == _transport.LocalId ? _voice.LocalSpeaking : _voice.IsSpeaking(m.Id));
            return (m, speaking);
        }).ToList();
        UpdateTileSpeaking();
        var sig = string.Join("|", rows.Select(r => $"{r.m.Id}{r.m.Name}{r.m.IsAuthority}{r.speaking}"));
        if (sig != _membersSig)
        {
            _membersSig = sig;
            _members.Children.Clear();
            foreach (var (m, speaking) in rows)
            {
                var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
                var av = Skin.Avatar(m.Name, 32);
                if (speaking) { av.BorderBrush = Skin.Good; av.BorderThickness = new Thickness(2); }
                g.Children.Add(av);
                var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center };
                name.Children.Add(new TextBlock { Text = m.Name, FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 });
                if (m.Id == _transport.LocalId) name.Children.Add(new TextBlock { Text = "(sen)", FontSize = 12, Foreground = Skin.Dim, VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(name, 1); g.Children.Add(name);
                var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                if (speaking) icons.Children.Add(Skin.Icon(Skin.Icons.Volume, 16, Skin.Good));
                if (m.IsAuthority) { var c = Skin.Icon(Skin.Icons.Crown, 16, Skin.Warn); ToolTip.SetTip(c, "Oda sahibi"); icons.Children.Add(c); }
                Grid.SetColumn(icons, 2); g.Children.Add(icons);
                _members.Children.Add(g);
            }
            _membersHeader.Text = $"İZLEYENLER · {rows.Count}";
            UpdateRoomPill();
        }
        if (_hostOnly.IsEnabled != (_transport is not LocalTransport && _session.IsAuthority)) UpdateSessionUi();
    }
}
