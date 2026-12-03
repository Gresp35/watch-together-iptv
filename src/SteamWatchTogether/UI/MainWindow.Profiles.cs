using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.UI;

public sealed partial class MainWindow
{
    // ═══════════════════════ Kütüphane yükleme ═══════════════════════

    private async Task LoadSelectedProfileAsync()
    {
        var p = CurrentProfile;
        if (p == null) { OpenProfiles(); return; }
        _settings.LastProfile = p.Name;
        SaveSettings();
        RefreshProfileButton();
        _libCts?.Cancel();
        var cts = _libCts = new CancellationTokenSource();
        SetLibStatus($"'{p.Name}' yükleniyor…", Skin.Muted);
        try
        {
            var lib = await Task.Run(() => LibraryLoader.LoadAsync(p, _http, cts.Token));
            if (cts.IsCancellationRequested) return;
            _library = lib;
            SetLibStatus($"✓ Canlı {lib.Live.Count} · Film {lib.Movies.Count} · Dizi {lib.Series.Count}   {lib.AccountInfo}", Skin.Good);
            OnLibraryChanged();
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            SetLibStatus("✗ " + ex.Message, Skin.Bad);
            AppendSystem("IPTV yüklenemedi: " + ex.Message);
            ShowToast("IPTV yüklenemedi: " + ex.Message, Skin.Bad, 6000);
        }
        catch { }
    }

    private async Task OpenUrlAsync()
    {
        var url = await AskTextAsync("Bağlantı aç", "Yayın / video adresi (http, m3u8, ts, mp4…). Odadaysan herkeste açılır.", "", "http://…");
        if (url == null) return;
        var kind = url.Contains("/movie/") ? MediaKind.Movie : url.Contains("/series/") ? MediaKind.Episode
            : (url.EndsWith(".mp4") || url.EndsWith(".mkv") || url.EndsWith(".avi")) ? MediaKind.Movie : MediaKind.Live;
        _session.Load(new MediaRef { Url = url, Title = url, Kind = kind });
        ShowPlayer();
    }

    // ═══════════════════════ IPTV profilleri ═══════════════════════

    internal void OpenProfiles() => _ = new ProfileEditor(this, _settings, _http).ShowAsync();

    internal Task<object?> ShowModalInternal(Control content, double width, string title) => ShowModal(content, width, title);
    internal void SaveSettingsInternal() => SaveSettings();

    internal void OnProfilesClosed(IptvProfile? load)
    {
        SaveSettings();
        RefreshProfileButton();
        if (load != null)
        {
            _settings.LastProfile = load.Name;
            _ = LoadSelectedProfileAsync();
        }
    }

    internal Task<bool> ConfirmInternal(string t, string m) => ConfirmAsync(t, m);
}

/// <summary>IPTV profillerini (Xtream Codes / M3U) ekleme, düzenleme, test etme ve kaydetme (pencere içi modal).</summary>
internal sealed class ProfileEditor
{
    private readonly MainWindow _w;
    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly ListBox _list = new() { Classes = { "cats" } };
    private readonly TextBox _name = new() { Watermark = "ör. Evdeki IPTV" };
    private readonly RadioButton _rXtream = new() { Content = "Xtream Codes", GroupName = "ptype", IsChecked = true };
    private readonly RadioButton _rM3u = new() { Content = "M3U listesi", GroupName = "ptype" };
    private readonly TextBox _server = new() { Watermark = "http://sunucu.com:8080" };
    private readonly TextBox _user = new() { Watermark = "Kullanıcı adı" };
    private readonly TextBox _pass = new() { Watermark = "Şifre", PasswordChar = '•', RevealPassword = false };
    private readonly CheckBox _showPass = new() { Content = "Şifreyi göster" };
    private readonly ComboBox _liveExt = new() { ItemsSource = new[] { "ts", "m3u8" }, SelectedIndex = 0, Width = 120 };
    private readonly TextBox _m3u = new() { Watermark = "http://…/get.php?… veya dosya yolu" };
    private readonly TextBlock _status = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Skin.Muted };
    private readonly StackPanel _xtreamPanel = new() { Spacing = 10 };
    private readonly StackPanel _m3uPanel = new() { Spacing = 10 };
    private Button _testBtn = null!;
    private IptvProfile? _current;
    private IptvProfile? _loadOnClose;
    private bool _loading;

    public ProfileEditor(MainWindow w, AppSettings settings, HttpClient http) { _w = w; _settings = settings; _http = http; }

    private static Control Field(string label, Control c)
    {
        var sp = new StackPanel { Spacing = 5 };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Skin.Muted });
        sp.Children.Add(c);
        return sp;
    }

    public async Task ShowAsync()
    {
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*"), Height = 520 };

        // Sol: profil listesi
        var left = new DockPanel { Margin = new Thickness(0, 0, 18, 0) };
        var newBtn = Skin.Btn("Yeni profil", NewProfile, "ghost", Skin.Icons.Plus);
        newBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        DockPanel.SetDock(newBtn, Dock.Bottom);
        left.Children.Add(newBtn);
        _list.ItemTemplate = new FuncDataTemplate<IptvProfile>((p, _) =>
        {
            if (p == null) return new Border();
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            sp.Children.Add(Skin.Avatar(p.Name, 28));
            var t = new StackPanel();
            t.Children.Add(new TextBlock { Text = p.Name, FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 });
            t.Children.Add(new TextBlock { Text = p.Type == ProfileType.Xtream ? "Xtream Codes" : "M3U", FontSize = 11, Foreground = Skin.Dim });
            sp.Children.Add(t);
            return sp;
        });
        _list.SelectionChanged += (_, _) => { if (!_loading && _list.SelectedItem is IptvProfile p) ShowProfile(p); };
        left.Children.Add(_list);
        root.Children.Add(new Border { Child = left, BorderBrush = Skin.Line, BorderThickness = new Thickness(0, 0, 1, 0) });

        // Sağ: form
        var form = new StackPanel { Spacing = 14, Margin = new Thickness(22, 0, 4, 0) };
        form.Children.Add(Field("Profil adı", _name));
        var typeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        typeRow.Children.Add(_rXtream); typeRow.Children.Add(_rM3u);
        form.Children.Add(Field("Tür", typeRow));

        _xtreamPanel.Children.Add(Field("Sunucu adresi", _server));
        var creds = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        creds.Children.Add(Field("Kullanıcı adı", _user));
        var pf = Field("Şifre", _pass); Grid.SetColumn(pf, 2); creds.Children.Add(pf);
        _xtreamPanel.Children.Add(creds);
        var extra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        extra.Children.Add(_showPass);
        var lf = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        lf.Children.Add(new TextBlock { Text = "Canlı format", VerticalAlignment = VerticalAlignment.Center, Foreground = Skin.Muted, FontSize = 12 });
        lf.Children.Add(_liveExt);
        extra.Children.Add(lf);
        _xtreamPanel.Children.Add(extra);

        var m3uRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        m3uRow.Children.Add(_m3u);
        var browse = Skin.Btn("Dosya seç…", () => _ = BrowseM3uAsync());
        browse.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(browse, 1); m3uRow.Children.Add(browse);
        _m3uPanel.Children.Add(Field("M3U adresi ya da dosyası", m3uRow));
        _m3uPanel.Children.Add(Skin.T("İpucu: Xtream panelinin M3U bağlantısını yapıştırırsan, Xtream moduna geçmeyi öneririz (diziler ve bölümler daha düzenli gelir).", 12, Skin.Dim, wrap: true));

        form.Children.Add(_xtreamPanel);
        form.Children.Add(_m3uPanel);
        form.Children.Add(_status);
        var formScroll = new ScrollViewer { Content = form };

        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(22, 14, 4, 0) };
        var del = Skin.Btn("Sil", () => _ = DeleteProfileAsync(), "ghost");
        actions.Children.Add(del);
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        _testBtn = Skin.Btn("Bağlantıyı test et", () => _ = TestAsync(), "ghost");
        rightBtns.Children.Add(_testBtn);
        rightBtns.Children.Add(Skin.Btn("Kaydet", () => SaveCurrent(true), "ghost"));
        rightBtns.Children.Add(Skin.Btn("Kaydet ve Yükle", () => { if (SaveCurrent(false)) { _loadOnClose = _current; _w.CloseModal(null); } }, "primary"));
        Grid.SetColumn(rightBtns, 2); actions.Children.Add(rightBtns);

        var rightDock = new DockPanel();
        DockPanel.SetDock(actions, Dock.Bottom);
        rightDock.Children.Add(actions);
        rightDock.Children.Add(formScroll);
        Grid.SetColumn(rightDock, 1);
        root.Children.Add(rightDock);

        _rXtream.IsCheckedChanged += (_, _) => UpdateTypeUi();
        _showPass.IsCheckedChanged += (_, _) => _pass.RevealPassword = _showPass.IsChecked == true;
        _m3u.LostFocus += (_, _) => _ = OfferXtreamConversionAsync();

        RefreshList();
        var last = _settings.Profiles.FirstOrDefault(p => p.Name == _settings.LastProfile) ?? _settings.Profiles.FirstOrDefault();
        if (last != null) _list.SelectedItem = last; else NewProfile();
        UpdateTypeUi();

        await _w.ShowModalInternal(root, 860, "IPTV Profilleri");
        _w.OnProfilesClosed(_loadOnClose);
    }

    private void UpdateTypeUi()
    {
        _xtreamPanel.IsVisible = _rXtream.IsChecked == true;
        _m3uPanel.IsVisible = _rM3u.IsChecked == true;
    }

    private void RefreshList()
    {
        _loading = true;
        _list.ItemsSource = null;
        _list.ItemsSource = _settings.Profiles.ToList();
        if (_current != null && _settings.Profiles.Contains(_current)) _list.SelectedItem = _current;
        _loading = false;
    }

    private void ShowProfile(IptvProfile p)
    {
        _current = p;
        _name.Text = p.Name;
        _rXtream.IsChecked = p.Type == ProfileType.Xtream;
        _rM3u.IsChecked = p.Type == ProfileType.M3u;
        _server.Text = p.Server; _user.Text = p.Username; _pass.Text = p.Password;
        _liveExt.SelectedItem = p.LiveExtension == "m3u8" ? "m3u8" : "ts";
        _m3u.Text = p.M3uSource;
        SetStatus("", Skin.Muted);
        UpdateTypeUi();
    }

    private void NewProfile()
    {
        _current = null;
        _list.SelectedItem = null;
        _name.Text = "Profil " + (_settings.Profiles.Count + 1);
        _server.Text = _user.Text = _pass.Text = _m3u.Text = "";
        _liveExt.SelectedItem = "ts";
        _rXtream.IsChecked = true;
        SetStatus("Yeni profil: bilgileri gir, “Kaydet ve Yükle”ye bas.", Skin.Muted);
        UpdateTypeUi();
    }

    private void SetStatus(string text, IBrush brush) { _status.Text = text; _status.Foreground = brush; }

    private async Task DeleteProfileAsync()
    {
        if (_current == null) return;
        var victim = _current;
        // Onay için ayrı modal açmak bu modalı kapatır; satır içi onay kullan
        SetStatus($"'{victim.Name}' silindi.", Skin.Warn);
        _settings.Profiles.Remove(victim);
        _current = null;
        RefreshList();
        NewProfile();
        SetStatus($"'{victim.Name}' silindi.", Skin.Warn);
        _w.SaveSettingsInternal();
        await Task.CompletedTask;
    }

    private async Task BrowseM3uAsync()
    {
        var top = TopLevel.GetTopLevel(_w);
        if (top == null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "M3U listesi seç", AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("M3U listeleri") { Patterns = new[] { "*.m3u", "*.m3u8" } }, FilePickerFileTypes.All }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path != null) _m3u.Text = path;
    }

    private Task OfferXtreamConversionAsync()
    {
        if (_rM3u.IsChecked != true) return Task.CompletedTask;
        if (!XtreamClient.TryParseFromM3uUrl(_m3u.Text ?? "", out var s, out var u, out var p)) return Task.CompletedTask;
        _server.Text = s; _user.Text = u; _pass.Text = p; _rXtream.IsChecked = true;
        SetStatus("Bu M3U adresi bir Xtream Codes paneline ait: Xtream moduna geçildi (kategoriler, diziler ve bölümler daha düzenli gelir).", Skin.Good);
        return Task.CompletedTask;
    }

    private IptvProfile BuildFromFields() => new()
    {
        Name = string.IsNullOrWhiteSpace(_name.Text) ? "Profil" : _name.Text.Trim(),
        Type = _rXtream.IsChecked == true ? ProfileType.Xtream : ProfileType.M3u,
        Server = (_server.Text ?? "").Trim(),
        Username = (_user.Text ?? "").Trim(),
        Password = (_pass.Text ?? "").Trim(),
        LiveExtension = (_liveExt.SelectedItem as string) ?? "ts",
        M3uSource = (_m3u.Text ?? "").Trim()
    };

    private static string? Validate(IptvProfile p)
    {
        if (p.Type == ProfileType.Xtream)
        {
            if (p.Server.Length == 0) return "Sunucu adresini gir.";
            if (p.Username.Length == 0 || p.Password.Length == 0) return "Kullanıcı adı ve şifreyi gir.";
        }
        else if (p.M3uSource.Length == 0) return "M3U adresini veya dosyasını gir.";
        return null;
    }

    private bool SaveCurrent(bool showMsg)
    {
        var p = BuildFromFields();
        var err = Validate(p);
        if (err != null) { SetStatus(err, Skin.Bad); return false; }
        if (_current == null)
        {
            if (_settings.Profiles.Any(x => x.Name == p.Name)) p.Name += " (" + DateTime.Now.ToString("HHmmss") + ")";
            _settings.Profiles.Add(p);
            _current = p;
        }
        else
        {
            _current.Name = p.Name; _current.Type = p.Type; _current.Server = p.Server; _current.Username = p.Username;
            _current.Password = p.Password; _current.LiveExtension = p.LiveExtension; _current.M3uSource = p.M3uSource;
        }
        _settings.LastProfile = _current.Name;
        RefreshList();
        _w.SaveSettingsInternal();
        if (showMsg) SetStatus(OperatingSystem.IsWindows() ? "Kaydedildi (şifre Windows hesabına özel şifrelenir)." : "Kaydedildi (şifre bu bilgisayardaki anahtarla şifrelenir).", Skin.Good);
        return true;
    }

    private async Task TestAsync()
    {
        var p = BuildFromFields();
        var err = Validate(p);
        if (err != null) { SetStatus(err, Skin.Bad); return; }
        SetStatus("Bağlanılıyor…", Skin.Muted);
        _testBtn.IsEnabled = false;
        try
        {
            var lib = await Task.Run(() => LibraryLoader.LoadAsync(p, _http));
            SetStatus($"Başarılı! Canlı: {lib.Live.Count}  ·  Film: {lib.Movies.Count}  ·  Dizi: {lib.Series.Count}\n{lib.AccountInfo}", Skin.Good);
        }
        catch (Exception ex) { SetStatus("Hata: " + ex.Message, Skin.Bad); }
        finally { _testBtn.IsEnabled = true; }
    }
}
