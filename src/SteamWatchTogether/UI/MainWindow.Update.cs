using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Update;

namespace SteamWatchTogether.UI;

// Açılışta GitHub'dan yeni sürüm denetimi ve tek tıkla güncelleme.
public sealed partial class MainWindow
{
    private bool _updating;

    private bool UpdateCheckEnabled =>
        // Otomasyonlu test pencereleri gerçek GitHub'a bakmasın (sahte sunucu verilmişse bakar).
        _opts.AutomationPort == null || Updater.ApiOverridden;

    private async Task CheckForUpdatesAsync()
    {
        ShowUpdatedToastIfNeeded();
        if (!UpdateCheckEnabled) return;
        await Task.Delay(2500);
        UpdateInfo? info;
        try { info = await Updater.CheckAsync(); }
        catch (Exception ex) { AppLog.Crash(new Exception("Güncelleme denetimi başarısız", ex)); return; }
        if (info == null || _closing) return;

        // Açık bir pencere (ör. ilk açılıştaki IPTV ekleme) varsa kapanmasını bekle.
        while (ModalOpen && !_closing) await Task.Delay(1500);
        if (!_closing) ShowUpdatePrompt(info);
    }

    private void ShowUpdatedToastIfNeeded()
    {
        try
        {
            string file = Path.Combine(ProfileStore.DataDir, "last_version.txt");
            string now = Updater.CurrentVersion.ToString();
            string? before = File.Exists(file) ? File.ReadAllText(file).Trim() : null;
            if (before != null && before != now && Version.TryParse(before, out var b) && b < Updater.CurrentVersion)
                ShowToast($"✓ Uygulama v{now} sürümüne güncellendi", Skin.Good, 6000);
            Directory.CreateDirectory(ProfileStore.DataDir);
            File.WriteAllText(file, now);
        }
        catch { }
    }

    internal void ShowUpdatePrompt(UpdateInfo info, bool autoStart = false)
    {
        var status = Skin.T($"Şu an v{Updater.CurrentVersion} kullanıyorsun. Güncelleme indirilip kurulacak, uygulama kendiliğinden yeniden açılacak.", 14, Skin.Muted, wrap: true);
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6, IsVisible = false, Margin = new Thickness(0, 14, 0, 0) };
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(status);

        string notes = CleanNotes(info.Notes);
        if (notes.Length > 0)
        {
            stack.Children.Add(Skin.T("Yenilikler", 15, Skin.Text, FontWeight.SemiBold));
            stack.Children.Add(new ScrollViewer
            {
                MaxHeight = 220,
                Content = new TextBlock { Text = notes, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Skin.Muted, LineHeight = 19 },
            });
        }
        stack.Children.Add(bar);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        Button? updateBtn = null;
        var later = Skin.Btn("Sonra", () => { if (!_updating) CloseModal(null); }, "ghost");
        updateBtn = Skin.Btn("Şimdi güncelle", () => _ = RunUpdateAsync(info, status, bar, buttons), "white");
        buttons.Children.Add(later);
        buttons.Children.Add(updateBtn);
        stack.Children.Add(buttons);

        _ = ShowModal(stack, 540, $"Yeni sürüm: {info.Tag}");
        if (autoStart) _ = RunUpdateAsync(info, status, bar, buttons);
    }

    private static string CleanNotes(string md)
    {
        var lines = md.Replace("\r", "").Split('\n')
            .Select(l => l.Replace("**", "").Replace("`", "").TrimEnd())
            .Select(l => l.StartsWith('#') ? l.TrimStart('#', ' ') : l)
            .Select(l => l.StartsWith("- ") || l.StartsWith("* ") ? "• " + l[2..] : l);
        var text = string.Join("\n", lines).Trim();
        return text.Length > 1500 ? text[..1500] + "…" : text;
    }

    private async Task RunUpdateAsync(UpdateInfo info, TextBlock status, ProgressBar bar, Panel buttons)
    {
        if (_updating) return;
        string? reason = Updater.CannotInstallReason();
        if (reason != null) { ShowManualUpdate(status, buttons, reason); return; }

        _updating = true;
        buttons.IsEnabled = false;
        bar.IsVisible = true;
        status.Foreground = Skin.Text;
        status.Text = "İndiriliyor…";
        try
        {
            double mb = info.Size / 1048576.0;
            var progress = new Progress<double>(f =>
            {
                bar.Value = f * 100;
                status.Text = mb > 0 ? $"İndiriliyor… {f * mb:0} / {mb:0} MB" : $"İndiriliyor… %{f * 100:0}";
            });
            string zip = await Updater.DownloadAsync(info, progress);
            status.Text = "Kuruluyor… Uygulama kapanıp yeni sürümle yeniden açılacak.";
            bar.IsIndeterminate = true;
            await Task.Run(() => Updater.StartInstall(zip));
            await Task.Delay(400);
            Close();
        }
        catch (Exception ex)
        {
            AppLog.Crash(new Exception("Güncelleme başarısız", ex));
            _updating = false;
            bar.IsVisible = false;
            bar.IsIndeterminate = false;
            ShowManualUpdate(status, buttons, "Güncelleme yapılamadı: " + ex.Message);
        }
    }

    private void ShowManualUpdate(TextBlock status, Panel buttons, string reason)
    {
        status.Text = reason;
        status.Foreground = Skin.Bad;
        buttons.IsEnabled = true;
        buttons.Children.Clear();
        buttons.Children.Add(Skin.Btn("Kapat", () => CloseModal(null), "ghost"));
        buttons.Children.Add(Skin.Btn("İndirme sayfasını aç", () => OpenInBrowser(Updater.ReleasesPage), "white"));
    }

    private static void OpenInBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsMacOS()) System.Diagnostics.Process.Start("open", url);
            else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) { AppLog.Crash(ex); }
    }

    // Otomasyon (test): denetle, varsa onay penceresini açıp güncellemeyi başlat.
    internal async Task<string> AutomationUpdate()
    {
        var info = await Updater.CheckAsync();
        if (info == null) return "none";
        ShowUpdatePrompt(info, autoStart: true);
        return "started " + info.Tag;
    }
}
