using Avalonia.Controls;
using Avalonia;
using Avalonia.VisualTree;
using SteamWatchTogether.Playback;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.UI;

/// <summary>Test otomasyonu erişimi (AutomationServer).</summary>
public sealed partial class MainWindow
{
    internal SyncSession Session => _session;
    internal ISyncTransport TransportForTests => _transport;
    internal VlcPlayerController PlayerForTests => _player;
    internal string LibStatusText => _libStatusText;
    internal string NowPlayingText => _nowPlayingText;
    internal bool PlayerVisibleForTests => _playerVisible;
    internal long FramesShownForTests => _surface.FramesShown;

    internal void AutomationLanHost(int port) => StartLanHost(port);
    internal Task AutomationLanJoin(string addr) => JoinLanAsync(addr);
    internal void AutomationLeave() => LeaveSession();
    internal void AutomationToggleFullscreen() => ToggleFullscreen();
    internal Task AutomationSteamHost() => CreateLobbyAsync();
    internal Task AutomationSteamJoin(ulong id) => JoinSteamLobbyAsync(id);
    internal Task AutomationSteamJoinCode(string code) { _joinBox.Text = code; return JoinByInputAsync(); }
    internal void AutomationBrowse() => ShowBrowse();
    internal void AutomationParty(bool open) => SetPartyOpen(open);

    internal void AutomationVoiceTest(bool on)
    {
        if (_voice == null) return;
        _voice.TestTone = on;
        _voice.SetTransmit(on, voiceActivated: false);
    }

    internal string AutomationTracks()
    {
        var p = _player.Player;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            audio = p.AudioTrack, spu = p.Spu,
            audios = p.AudioTrackDescription.Select(t => $"{t.Id}:{t.Name}").ToArray(),
            spus = p.SpuDescription.Select(t => $"{t.Id}:{t.Name}").ToArray(),
            menuOpen = _tracksFlyout?.IsOpen ?? false,
            audioLabels = _player.AudioLabels, subLabels = _player.SubtitleLabels,
        });
    }

    internal string AutomationTracksMenu()
    {
        if (_tracksButton == null) return "ERR";
        if (_tracksFlyout?.IsOpen != true) OpenTracksMenu();
        return string.Join(" | ", _tracksFlyout.Items.OfType<MenuItem>().Select(m => m.Header + ": " +
            string.Join(", ", m.Items.OfType<MenuItem>().Select(i => i.Header?.ToString()?.Trim()))));
    }

    /// <summary>Menüdeki öğeye gerçek bir tıklama gibi basar (alt menüyü açar, öğeye Click olayı gönderir).</summary>
    internal string AutomationTracksClick(int group, int item)
    {
        if (_tracksFlyout == null) return "ERR";
        var g = _tracksFlyout.Items.OfType<MenuItem>().ElementAtOrDefault(group);
        var mi = g?.Items.OfType<MenuItem>().ElementAtOrDefault(item);
        if (mi == null) return "ERR no item";
        g!.IsSubMenuOpen = true;
        mi.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        return "OK " + mi.Header;
    }


    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Kontrolün ortasına, kendi penceresine (popup dahil) Windows fare mesajları gönderir: Avalonia'nın gerçek giriş hattından geçer,
    /// kullanıcının imlecini oynatmaz. Yalnızca Windows (testler için).
    /// </summary>
    private static async Task<string> RawClick(Control c, bool hoverOnly = false)
    {
        var top = TopLevel.GetTopLevel(c);
        if (top == null) return "no toplevel (" + c.GetVisualRoot()?.GetType().Name + ")";
        var hwnd = top.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
        {
            var impl = top.GetType().GetProperty("PlatformImpl", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(top);
            var h = impl?.GetType().GetProperty("Handle")?.GetValue(impl) as Avalonia.Platform.IPlatformHandle;
            hwnd = h?.Handle ?? IntPtr.Zero;
        }
        if (hwnd == IntPtr.Zero) return "no hwnd " + top.GetType().Name;
        var p = c.TranslatePoint(new Avalonia.Point(c.Bounds.Width / 2, c.Bounds.Height / 2), top);
        if (p == null) return "no point";
        double sc = top.RenderScaling;
        int x = (int)(p.Value.X * sc), y = (int)(p.Value.Y * sc);
        var lp = (IntPtr)((y << 16) | (x & 0xFFFF));
        SendMessageW(hwnd, 0x0200, IntPtr.Zero, lp); // WM_MOUSEMOVE
        await Task.Delay(150);
        if (hoverOnly) return "hover " + top.GetType().Name;
        SendMessageW(hwnd, 0x0201, (IntPtr)1, lp);   // WM_LBUTTONDOWN (MK_LBUTTON)
        await Task.Delay(60);
        SendMessageW(hwnd, 0x0202, IntPtr.Zero, lp); // WM_LBUTTONUP
        await Task.Delay(150);
        return "clicked " + top.GetType().Name;
    }

    /// <summary>Gerçek fare akışı: düğme → menü → alt menü → öğe.</summary>
    internal async Task<string> AutomationTracksRaw(int group, int item)
    {
        if (_tracksButton == null) return "ERR";
        var log = new List<string>();
        // Gerçek bir tıklama pencereyi öne getirir; yapay mesajlar getirmez (testler arka arkaya pencere açar)
        Activate();
        await Task.Delay(200);
        // Önceki menü kapandıktan hemen sonra gönderilen yapay tıklama bazen düşüyor: bir kez daha dene (kullanıcının tekrar tıklaması gibi)
        for (int attempt = 0; attempt < 2 && _tracksFlyout?.IsOpen != true; attempt++)
        {
            log.Add("btn " + await RawClick(_tracksButton));
            await Task.Delay(300);
        }
        if (_tracksFlyout == null) return "ERR no flyout";
        log.Add("open=" + _tracksFlyout.IsOpen);
        var g = _tracksFlyout.Items.OfType<MenuItem>().ElementAtOrDefault(group);
        if (g == null) return string.Join("; ", log) + "; no group";
        log.Add("group " + await RawClick(g));
        await Task.Delay(600);
        log.Add("sub=" + g.IsSubMenuOpen);
        var mi = g.Items.OfType<MenuItem>().ElementAtOrDefault(item);
        if (mi == null) return string.Join("; ", log) + "; no item";
        log.Add("item(" + mi.Header + ") " + await RawClick(mi));
        await Task.Delay(300);
        log.Add("open=" + _tracksFlyout.IsOpen);
        return string.Join("; ", log);
    }

    internal void AutomationAddSubtitle(string path) =>
        _player.Player.AddSlave(LibVLCSharp.Shared.MediaSlaveType.Subtitle, new Uri(path).AbsoluteUri, true);

    internal string AutomationMediaState() => System.Text.Json.JsonSerializer.Serialize(new
    {
        active = _voice != null,
        audioSent = _voice?.AudioPacketsSent ?? 0,
        audioRecv = _voice?.AudioPacketsReceived ?? 0,
        videoSent = _voice?.VideoFramesSent ?? 0,
        videoRecv = _voice?.VideoFramesReceived ?? 0,
        micError = _voice?.MicError,
        outputError = _voice?.OutputError,
        camera = _camera?.Name,
        tiles = _tiles.ToDictionary(t => t.Key, t => t.Value.Frames),
        speaking = _transport.Members.Where(m => _voice != null && (m.Id == _transport.LocalId ? _voice.LocalSpeaking : _voice.IsSpeaking(m.Id))).Select(m => m.Name).ToArray(),
    });

    internal void AutomationShowPage(string name) => ShowPage(name switch
    {
        "live" => NavPage.Live, "movies" => NavPage.Movies, "series" => NavPage.Series, _ => NavPage.Home
    });

    internal void AutomationOpenDetail(string kind, int index)
    {
        if (_library == null) return;
        if (kind == "movie" && _library.Movies.Count > index) OpenDetail(_library.Movies[index], _library.Movies.Cast<object>().ToList());
        if (kind == "series" && _library.Series.Count > index) OpenDetail(_library.Series[index]);
    }

    internal void AutomationSelectProfileAndLoad(string name)
    {
        var p = _settings.Profiles.FirstOrDefault(x => x.Name == name);
        if (p != null) { _settings.LastProfile = p.Name; _ = LoadSelectedProfileAsync(); }
    }

    internal void AutomationPlayFirst(string tab, int index)
    {
        if (_library == null) return;
        if (tab == "live" && _library.Live.Count > index) PlayItem(_library.Live[index], _library.Live, index);
        if (tab == "movie" && _library.Movies.Count > index) PlayItem(_library.Movies[index], _library.Movies, index);
    }

    internal async Task AutomationPlaySeries(int seriesIndex, int episodeIndex)
    {
        if (_library == null || _library.Series.Count <= seriesIndex) return;
        var eps = await _library.Series[seriesIndex].GetEpisodesAsync();
        if (eps.Count > episodeIndex) PlayItem(eps[episodeIndex], eps, episodeIndex);
    }
}
