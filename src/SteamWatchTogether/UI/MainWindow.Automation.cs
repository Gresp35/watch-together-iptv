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
