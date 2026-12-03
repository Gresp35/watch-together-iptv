using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;
using SteamWatchTogether.Video;
using SteamWatchTogether.Voice;

namespace SteamWatchTogether.UI;

/// <summary>Kamera (sohbet paneli), ses/görüntü cihaz seçimi ve YouTube bağlantısıyla oynatma.</summary>
public sealed partial class MainWindow
{
    // ═══════════════════════ Kamera ═══════════════════════

    private readonly Button _btnCam = new() { Classes = { "icon" } };
    private readonly Button _btnCamRoom = new() { Classes = { "icon" } };
    private readonly WrapPanel _camTiles = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
    private Border? _camGridBorder;
    private Control _camGrid => _camGridBorder ??= new Border
    {
        Child = new ScrollViewer { Content = _camTiles, MaxHeight = 330, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        Margin = new Thickness(0, 0, 0, 8),
        IsVisible = false,
    };
    private readonly Dictionary<string, CamTile> _tiles = new();
    private string? _expandedTile;
    private CameraCapture? _camera;
    private Task _cameraDisposing = Task.CompletedTask;
    private bool _cameraStarting;
    private MicCapture? _micTest;
    internal const string LocalTileId = "__me";

    private sealed class CamTile
    {
        public required Border Root;
        public required Image Image;
        public required TextBlock Label;
        public required Border Frame;
        public Bitmap? Bitmap;
        public long Frames;
    }

    private static Control BuildCamButtonContent(bool on)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        sp.Children.Add(Skin.Icon(on ? Skin.Icons.Camera : Skin.Icons.CameraOff, 18, on ? Skin.Red : null));
        sp.Children.Add(new TextBlock { Text = on ? "Kamera açık" : "Kamera", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = on ? Skin.Red : Skin.Muted });
        return sp;
    }

    private void UpdateCamButtons()
    {
        bool on = _camera != null;
        _btnCam.Content = BuildCamButtonContent(on);
        _btnCamRoom.Content = Skin.Icon(on ? Skin.Icons.Camera : Skin.Icons.CameraOff, 20, on ? Skin.Red : null);
        ToolTip.SetTip(_btnCamRoom, on ? "Kamerayı kapat" : "Kamerayı aç");
    }

    internal async Task ToggleCameraAsync()
    {
        if (_camera != null) { StopCamera(notify: true); return; }
        await StartCameraAsync(_settings.CameraKey);
    }

    internal async Task<bool> StartCameraAsync(string? key)
    {
        if (_cameraStarting) return false;
        if (_voice == null) { ShowToast("Kamera için önce bir oda kur ya da koda katıl.", Skin.Warn); return false; }
        _cameraStarting = true;
        _btnCam.IsEnabled = _btnCamRoom.IsEnabled = false;
        try
        {
            await _cameraDisposing; // önceki kamera bırakılmadan aynı cihaz yeniden açılamaz
            var cam = await Task.Run(() => CameraCapture.StartAsync(key));
            if (_voice == null || _closing) { cam.Dispose(); return false; }
            StopCamera(notify: false);
            _camera = cam;
            cam.Frame += OnLocalCameraFrame;
            AppendSystem($"Kameran açık: {cam.Name}");
            return true;
        }
        catch (Exception ex)
        {
            ShowToast("Kamera açılamadı: " + ex.Message, Skin.Bad, 6000);
            AppendSystem("Kamera açılamadı: " + ex.Message);
            return false;
        }
        finally
        {
            _cameraStarting = false;
            _btnCam.IsEnabled = _btnCamRoom.IsEnabled = _voice != null;
            UpdateCamButtons();
        }
    }

    internal void StopCamera(bool notify)
    {
        var cam = _camera;
        _camera = null;
        _testCamTimer?.Dispose(); _testCamTimer = null;
        if (cam != null)
        {
            cam.Frame -= OnLocalCameraFrame;
            _cameraDisposing = Task.Run(cam.Dispose);
        }
        if (cam != null || notify) _voice?.SendVideoOff();
        RemoveCameraTile(LocalTileId);
        if (_btnCam.Content != null) UpdateCamButtons();
    }

    private void OnLocalCameraFrame(byte[] jpeg)
    {
        _voice?.SendVideoFrame(jpeg);
        Ui(() => ShowTileFrame(LocalTileId, jpeg));
    }

    private void OnRemoteVideo(string id, byte[] jpeg) => ShowTileFrame(id, jpeg);

    private string NameOf(string id)
    {
        if (id == LocalTileId) return "Sen";
        return _transport?.Members.FirstOrDefault(m => m.Id == id)?.Name ?? "Katılımcı";
    }

    private void ShowTileFrame(string id, byte[] jpeg)
    {
        if (id == LocalTileId && _camera == null && _testCamTimer == null) return; // kapatıldıktan sonra gelen geç kare
        Bitmap bmp;
        try { bmp = new Bitmap(new MemoryStream(jpeg)); } catch { return; }
        if (!_tiles.TryGetValue(id, out var tile))
        {
            tile = CreateTile(id);
            _tiles[id] = tile;
            // Kendi görüntün hep başta
            if (id == LocalTileId) _camTiles.Children.Insert(0, tile.Root); else _camTiles.Children.Add(tile.Root);
            LayoutTiles();
        }
        var old = tile.Bitmap;
        tile.Bitmap = bmp;
        tile.Image.Source = bmp;
        tile.Frames++;
        old?.Dispose();
    }

    private CamTile CreateTile(string id)
    {
        var img = new Image { Stretch = Stretch.UniformToFill };
        if (id == LocalTileId) { img.RenderTransform = new ScaleTransform(-1, 1); img.RenderTransformOrigin = RelativePoint.Center; } // ayna
        var label = new TextBlock { Text = NameOf(id), FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
        var labelBg = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#99000000")), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(6), Child = label,
        };
        var frame = new Border { BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(8) };
        var grid = new Grid();
        grid.Children.Add(img);
        grid.Children.Add(labelBg);
        grid.Children.Add(frame);
        var root = new Border
        {
            CornerRadius = new CornerRadius(8), ClipToBounds = true, Background = Brushes.Black, Margin = new Thickness(0, 0, 6, 6),
            Child = grid, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(root, "Büyütmek / küçültmek için tıkla");
        root.Tapped += (_, _) => { _expandedTile = _expandedTile == id ? null : id; LayoutTiles(); };
        return new CamTile { Root = root, Image = img, Label = label, Frame = frame };
    }

    private void LayoutTiles()
    {
        int n = _tiles.Count;
        _camGrid.IsVisible = n > 0;
        const double full = 326, half = 160;
        foreach (var (id, t) in _tiles)
        {
            double w = n == 1 || id == _expandedTile ? full : half;
            t.Root.Width = w;
            t.Root.Height = Math.Round(w * 3 / 4);
            t.Label.Text = NameOf(id);
        }
        FitPartyLayout();
    }

    internal void RemoveCameraTile(string id)
    {
        if (!_tiles.Remove(id, out var t)) return;
        _camTiles.Children.Remove(t.Root);
        t.Image.Source = null;
        t.Bitmap?.Dispose();
        if (_expandedTile == id) _expandedTile = null;
        LayoutTiles();
    }

    private void ClearCameraTiles()
    {
        foreach (var id in _tiles.Keys.ToList()) RemoveCameraTile(id);
    }

    private void UpdateTileSpeaking()
    {
        if (_tiles.Count == 0 || _voice == null) return;
        foreach (var (id, t) in _tiles)
        {
            bool speaking = id == LocalTileId ? _voice.LocalSpeaking : _voice.IsSpeaking(id);
            t.Frame.BorderBrush = speaking ? Skin.Good : Brushes.Transparent;
        }
    }

    // Test: kamerasız makinede sentetik görüntü (otomasyon)
    private IDisposable? _testCamTimer;
    internal void StartTestCamera()
    {
        if (_voice == null) return;
        StopCamera(notify: false);
        int n = 0;
        _testCamTimer = DispatcherTimer.Run(() =>
        {
            var jpeg = TestPattern(n++);
            if (jpeg != null) { _voice?.SendVideoFrame(jpeg); ShowTileFrame(LocalTileId, jpeg); }
            return true;
        }, TimeSpan.FromMilliseconds(100));
        UpdateCamButtons();
    }

    private static byte[]? TestPattern(int n)
    {
        using var bmp = new SkiaSharp.SKBitmap(320, 240);
        using (var c = new SkiaSharp.SKCanvas(bmp))
        {
            c.Clear(SkiaSharp.SKColor.FromHsl(n * 7 % 360, 70, 40));
            using var p = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White, IsAntialias = true };
            c.DrawCircle(160 + (float)Math.Sin(n / 5.0) * 100, 120, 30, p);
        }
        return CameraCapture.Encode(bmp, 384, 288, 70);
    }

    // ═══════════════════════ Ses ve görüntü cihazları ═══════════════════════

    private static double LevelToFraction(float level)
    {
        if (level <= 0.00001f) return 0;
        double db = 20 * Math.Log10(level);
        return Math.Clamp((db + 60) / 60, 0, 1);
    }

    private static float SliderToThreshold(double v) => (float)Math.Pow(10, (-60 + v * 0.4) / 20);
    private static double ThresholdToSlider(float t) => Math.Clamp((20 * Math.Log10(Math.Max(t, 0.0001f)) + 60) / 0.4, 0, 100);

    internal async Task OpenDeviceSettingsAsync()
    {
        var mics = AudioDevices.Microphones();
        var speakers = AudioDevices.Speakers();
        IReadOnlyList<CameraInfo> cams = Array.Empty<CameraInfo>();
        try { cams = await Task.Run(Cameras.List); } catch { }

        ComboBox Combo(IEnumerable<string> items, int selected)
        {
            var cb = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 13 };
            foreach (var i in items) cb.Items.Add(new ComboBoxItem { Content = i });
            cb.SelectedIndex = Math.Max(0, selected);
            return cb;
        }
        TextBlock Label(string t) => new() { Text = t, FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Skin.Muted, LetterSpacing = 1, Margin = new Thickness(0, 6, 0, 0) };

        var micNames = new List<string?> { null }; micNames.AddRange(mics);
        var micBox = Combo(micNames.Select(AudioDevices.Pretty), micNames.IndexOf(_settings.MicDevice));
        var spkNames = new List<string?> { null }; spkNames.AddRange(speakers);
        var spkBox = Combo(spkNames.Select(AudioDevices.Pretty), spkNames.IndexOf(_settings.SpeakerDevice));
        var camBox = Combo(cams.Count == 0 ? new[] { "Kamera bulunamadı" } : cams.Select(c => c.Name), cams.ToList().FindIndex(c => c.Key == _settings.CameraKey));
        camBox.IsEnabled = cams.Count > 0;

        // Mikrofon seviye göstergesi + hassasiyet
        var meterFill = new Border { Background = Skin.Good, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3), Width = 0 };
        var meterMark = new Border { Background = Skin.Warn, Width = 2, HorizontalAlignment = HorizontalAlignment.Left };
        var meter = new Grid { Height = 10, Margin = new Thickness(0, 4, 0, 0) };
        meter.Children.Add(new Border { Background = Skin.Card, CornerRadius = new CornerRadius(3) });
        meter.Children.Add(meterFill);
        meter.Children.Add(meterMark);
        var sens = new Slider { Minimum = 0, Maximum = 100, Value = ThresholdToSlider(_settings.VoiceThreshold), Margin = new Thickness(0, -4, 0, 0) };
        var micStatus = new TextBlock { FontSize = 11, Foreground = Skin.Dim, TextWrapping = TextWrapping.Wrap };

        float level = 0;
        void ReopenMic()
        {
            _micTest?.Dispose(); _micTest = null;
            try { _micTest = new MicCapture(micNames[Math.Max(0, micBox.SelectedIndex)]); micStatus.Text = "Konuş: çubuk sarı çizgiyi geçince açık mikrofonda sesin gider."; }
            catch (Exception ex) { micStatus.Text = "Mikrofon açılamadı: " + ex.Message; }
        }
        micBox.SelectionChanged += (_, _) => ReopenMic();
        ReopenMic();
        var buf = new short[MicCapture.SampleRate / 2];
        var meterTimer = DispatcherTimer.Run(() =>
        {
            if (_micTest != null)
            {
                int n = _micTest.Read(buf);
                if (n > 0) level = Math.Max(MicCapture.Rms(buf.AsSpan(Math.Max(0, n - 960), Math.Min(n, 960))), level * 0.6f);
                else level *= 0.85f;
            }
            double w = meter.Bounds.Width;
            meterFill.Width = w * LevelToFraction(level);
            meterMark.Margin = new Thickness(w * LevelToFraction(SliderToThreshold(sens.Value)), 0, 0, 0);
            meterFill.Background = level >= SliderToThreshold(sens.Value) ? Skin.Good : Skin.Dim;
            return true;
        }, TimeSpan.FromMilliseconds(50));

        // Kamera önizleme
        var preview = new Image { Stretch = Stretch.UniformToFill, RenderTransform = new ScaleTransform(-1, 1), RenderTransformOrigin = RelativePoint.Center };
        var previewText = new TextBlock { Text = "Önizleme için kamerayı seç", FontSize = 12, Foreground = Skin.Dim, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(10) };
        var previewHost = new Grid();
        previewHost.Children.Add(previewText);
        previewHost.Children.Add(preview);
        var previewBox = new Border { Width = 240, Height = 180, CornerRadius = new CornerRadius(8), ClipToBounds = true, Background = Brushes.Black, Child = previewHost, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        CameraCapture? previewCam = null;
        bool usingRoomCam = false;
        Bitmap? previewBmp = null;
        void OnPreview(byte[] jpeg) => Ui(() =>
        {
            try { var b = new Bitmap(new MemoryStream(jpeg)); preview.Source = b; previewBmp?.Dispose(); previewBmp = b; previewText.IsVisible = false; } catch { }
        });
        int previewToken = 0;
        async Task RestartPreview()
        {
            int my = ++previewToken;
            if (previewCam != null) { previewCam.Frame -= OnPreview; var pc = previewCam; previewCam = null; _cameraDisposing = Task.Run(pc.Dispose); }
            if (usingRoomCam && _camera != null) _camera.Frame -= OnPreview;
            usingRoomCam = false;
            preview.Source = null; previewText.IsVisible = true;
            if (cams.Count == 0) { previewText.Text = "Bu bilgisayarda kamera bulunamadı."; return; }
            var key = cams[Math.Max(0, camBox.SelectedIndex)].Key;
            if (_camera != null && key == (_settings.CameraKey ?? cams[0].Key))
            {
                // Odada açık kamera aynı cihaz: aynı görüntüyü kullan (kamera iki kez açılamaz)
                usingRoomCam = true; _camera.Frame += OnPreview; previewText.Text = "Kamera açılıyor…"; return;
            }
            if (_camera != null) { previewText.Text = "Önizleme için önce odadaki kamerayı kapat (kaydedince yeni kameraya geçer)."; return; }
            previewText.Text = "Kamera açılıyor…";
            try
            {
                await _cameraDisposing;
                var cam = await Task.Run(() => CameraCapture.StartAsync(key, fps: 15, maxW: 320, maxH: 240));
                if (my != previewToken || !ModalOpen) { _cameraDisposing = Task.Run(cam.Dispose); return; }
                previewCam = cam; cam.Frame += OnPreview;
            }
            catch (Exception ex) { if (my == previewToken) previewText.Text = "Kamera açılamadı: " + ex.Message; }
        }
        camBox.SelectionChanged += (_, _) => _ = RestartPreview();

        // Hoparlör testi
        var testSpk = Skin.Btn("Test sesi", () =>
        {
            var dev = spkNames[Math.Max(0, spkBox.SelectedIndex)];
            Task.Run(async () =>
            {
                try
                {
                    using var o = new OpenAlOutput(dev);
                    var pcm = new byte[48000 * 2 * 6 / 10];
                    for (int i = 0; i < pcm.Length / 2; i++)
                    {
                        double env = Math.Min(1, Math.Min(i / 2000.0, (pcm.Length / 2 - i) / 2000.0));
                        short v = (short)(Math.Sin(2 * Math.PI * (i < pcm.Length / 4 ? 660 : 880) * i / 48000.0) * 9000 * env);
                        pcm[2 * i] = (byte)v; pcm[2 * i + 1] = (byte)(v >> 8);
                    }
                    for (int off = 0; off < pcm.Length; off += 9600)
                    {
                        var chunk = pcm.AsSpan(off, Math.Min(9600, pcm.Length - off)).ToArray();
                        o.Queue("test", chunk, chunk.Length, 48000);
                    }
                    await Task.Delay(900);
                }
                catch (Exception ex) { Ui(() => ShowToast("Hoparlör açılamadı: " + ex.Message, Skin.Bad)); }
            });
        }, "ghost", Skin.Icons.Volume);

        var spkRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        spkRow.Children.Add(spkBox);
        testSpk.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(testSpk, 1); spkRow.Children.Add(testSpk);

        var sp = new StackPanel { Spacing = 6 };
        sp.Children.Add(Label("MİKROFON"));
        sp.Children.Add(micBox);
        sp.Children.Add(meter);
        var sensRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 6, 0, 0) };
        sensRow.Children.Add(new TextBlock { Text = "Açık mikrofon eşiği", FontSize = 12, Foreground = Skin.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        Grid.SetColumn(sens, 1); sensRow.Children.Add(sens);
        sp.Children.Add(sensRow);
        sp.Children.Add(micStatus);
        sp.Children.Add(Label("HOPARLÖR / KULAKLIK"));
        sp.Children.Add(spkRow);
        sp.Children.Add(Label("KAMERA"));
        sp.Children.Add(camBox);
        sp.Children.Add(previewBox);
        if (OperatingSystem.IsMacOS())
            sp.Children.Add(Skin.T("Mac: ilk kullanımda mikrofon/kamera izni sorulur. Sorulmazsa Sistem Ayarları → Gizlilik ve Güvenlik → Mikrofon / Kamera'dan Watch Together'a izin ver.", 11, Skin.Dim, wrap: true));

        bool saved = false;
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        btns.Children.Add(Skin.Btn("Vazgeç", () => CloseModal(null)));
        btns.Children.Add(Skin.Btn("Kaydet", () => { saved = true; CloseModal(true); }, "primary"));
        sp.Children.Add(btns);

        var scroll = new ScrollViewer { Content = sp, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var modal = ShowModal(scroll, 500, "Ses ve Görüntü");
        _ = RestartPreview();
        await modal;

        // Temizlik
        previewToken++;
        meterTimer.Dispose();
        _micTest?.Dispose(); _micTest = null;
        if (previewCam != null) { previewCam.Frame -= OnPreview; var pc = previewCam; _cameraDisposing = Task.Run(pc.Dispose); }
        if (usingRoomCam && _camera != null) _camera.Frame -= OnPreview;
        preview.Source = null; previewBmp?.Dispose();
        if (!saved) return;

        var newMic = micNames[Math.Max(0, micBox.SelectedIndex)];
        var newSpk = spkNames[Math.Max(0, spkBox.SelectedIndex)];
        var newCam = cams.Count > 0 ? cams[Math.Max(0, camBox.SelectedIndex)].Key : _settings.CameraKey;
        bool camChanged = newCam != _settings.CameraKey;
        _settings.MicDevice = newMic;
        _settings.SpeakerDevice = newSpk;
        _settings.CameraKey = newCam;
        _settings.VoiceThreshold = SliderToThreshold(sens.Value);
        SaveSettings();
        if (_voice != null)
        {
            _voice.SetMicDevice(newMic);
            if (_voice.OutputDevice != newSpk) _voice.SetOutputDevice(newSpk);
            _voice.VoiceThreshold = _settings.VoiceThreshold;
            if (_voice.OutputError != null) AppendSystem("Ses çıkışı açılamadı: " + _voice.OutputError);
        }
        if (camChanged && _camera != null) { StopCamera(notify: false); await StartCameraAsync(newCam); }
        ShowToast("Ses ve görüntü ayarları kaydedildi", Skin.Good, 2500);
    }

    // ═══════════════════════ YouTube ═══════════════════════

    private readonly TextBox _ytBox = new() { Watermark = "YouTube bağlantısını yapıştır", FontSize = 13 };
    private Button _ytPlay = null!;

    private Control BuildYouTubeCard()
    {
        var sp = new StackPanel { Spacing = 8 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(Skin.Icon(Skin.Icons.YouTube, 20, new SolidColorBrush(Color.Parse("#FF0033"))));
        head.Children.Add(new TextBlock { Text = "YouTube'dan birlikte izle", FontSize = 13, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(head);
        _ytBox.AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; _ = PlayYouTubeAsync(_ytBox.Text); } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ToolTip.SetTip(_ytBox, "YouTube bağlantısını yapıştır, Enter'a bas: odadaki herkeste aynı anda açılır; durdurma ve sarma senkron.");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(_ytBox);
        _ytPlay = Skin.Btn("Oynat", () => _ = PlayYouTubeAsync(_ytBox.Text), "primary", Skin.Icons.Play);
        _ytPlay.Margin = new Thickness(8, 0, 0, 0);
        _ytPlay.Padding = new Thickness(12, 7);
        Grid.SetColumn(_ytPlay, 1); row.Children.Add(_ytPlay);
        sp.Children.Add(row);
        return new Border { Background = Skin.Card, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10), Margin = new Thickness(0, 14, 0, 0), Child = sp };
    }

    /// <summary>YouTube bağlantısını odada (herkeste) oynatır.</summary>
    internal async Task<bool> PlayYouTubeAsync(string? text)
    {
        if (!YouTube.TryGetVideoId(text, out _)) { ShowToast("Geçerli bir YouTube bağlantısı yapıştır (youtube.com/watch?v=… ya da youtu.be/…).", Skin.Warn, 4500); return false; }
        if (_session.State.HostOnly && !_session.IsAuthority) { ShowToast("Oda sahibi kontrolü kilitledi; yalnızca o yeni video açabilir.", Skin.Warn); return false; }
        _ytPlay.IsEnabled = false;
        try
        {
            var info = await YouTube.GetInfoAsync(text!);
            long start = YouTube.StartMsFromUrl(text!);
            _ = YouTube.ResolveAsync(info.Url).ContinueWith(_ => { }, TaskScheduler.Default); // akışları önceden hazırla
            var media = new MediaRef { Url = info.Url, Title = info.Title, Kind = info.IsLive ? MediaKind.Live : MediaKind.Movie, SeriesName = info.Author };
            _session.Load(media);
            if (start > 0 && !info.IsLive) _session.Seek(start);
            _ytBox.Text = "";
            ShowPlayer();
            ShowToast("YouTube: " + info.Title, Skin.Good, 3500);
            return true;
        }
        catch (Exception ex)
        {
            ShowToast("YouTube videosu açılamadı: " + ex.Message, Skin.Bad, 6000);
            AppendSystem("YouTube videosu açılamadı: " + ex.Message);
            return false;
        }
        finally { _ytPlay.IsEnabled = true; }
    }

    private async Task PasteYouTubeAsync()
    {
        try
        {
            var text = Clipboard == null ? null : await Clipboard.GetTextAsync();
            if (YouTube.TryGetVideoId(text, out _) && await ConfirmAsync("YouTube", "Panodaki YouTube videosu odada birlikte izlensin mi?", "Birlikte izle", "Vazgeç"))
                await PlayYouTubeAsync(text);
        }
        catch { }
    }

    /// <summary>Sohbetteki YouTube bağlantısının altına "Birlikte izle" düğmesi.</summary>
    private void AddYouTubeAction(Panel body, string text)
    {
        if (!YouTube.TryGetVideoId(text, out _)) return;
        var b = Skin.Btn("Birlikte izle", () => _ = PlayYouTubeAsync(text), "ghost", Skin.Icons.YouTube);
        b.Padding = new Thickness(10, 5);
        b.FontSize = 12;
        b.HorizontalAlignment = HorizontalAlignment.Left;
        b.Margin = new Thickness(0, 4, 0, 0);
        body.Children.Add(b);
    }
}
