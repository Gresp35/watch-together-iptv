using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SteamWatchTogether.Iptv;
using SteamWatchTogether.Sync;

namespace SteamWatchTogether.UI;

/// <summary>
/// YALNIZCA test amaçlı: "--automation-port N" ile başlatılınca 127.0.0.1:N üzerinde satır tabanlı komut alır.
/// Uçtan uca testlerde gerçek iki uygulama penceresini dışarıdan sürmek ve durumlarını okumak için kullanılır.
/// Normal kullanımda kapalıdır.
/// </summary>
internal sealed class AutomationServer : IDisposable
{
    private readonly MainWindow _w;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<string> _chatLog = new();

    public AutomationServer(MainWindow w, int port)
    {
        _w = w;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = Loop();
    }

    public void RecordChat(string name, string text) { lock (_chatLog) _chatLog.Add($"{name}: {text}"); }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Handle(c);
        }
    }

    private async Task Handle(TcpClient c)
    {
        using (c)
        {
            var s = c.GetStream();
            var r = new StreamReader(s, Encoding.UTF8);
            var w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            string? line;
            try
            {
                while ((line = await r.ReadLineAsync()) != null)
                {
                    string resp;
                    try { resp = await Execute(line); }
                    catch (Exception ex) { resp = "ERR " + ex.Message; }
                    await w.WriteLineAsync(resp);
                }
            }
            catch { }
        }
    }

    private static Task<string> OnUi(Func<string> f)
        => Dispatcher.UIThread.InvokeAsync(() => { try { return f(); } catch (Exception ex) { return "ERR " + ex.Message; } }).GetTask();

    private static Task<string> OnUiAsync(Func<Task<string>> f)
        => Dispatcher.UIThread.InvokeAsync(async () => { try { return await f(); } catch (Exception ex) { return "ERR " + ex.Message; } });

    private Task<string> Execute(string line)
    {
        var sp = line.IndexOf(' ');
        var cmd = (sp < 0 ? line : line[..sp]).Trim().ToLowerInvariant();
        var arg = sp < 0 ? "" : line[(sp + 1)..].Trim();
        SyncSession S() => _w.Session;
        return cmd switch
        {
            "ping" => Task.FromResult("OK"),
            "update" => OnUiAsync(() => _w.AutomationUpdate()),
            "load" => OnUi(() =>
            {
                var parts = arg.Split('|');
                var kind = parts.Length > 2 && Enum.TryParse<MediaKind>(parts[2], true, out var k) ? k : MediaKind.Movie;
                S().Load(new MediaRef { Url = parts[0], Title = parts.Length > 1 ? parts[1] : parts[0], Kind = kind });
                return "OK";
            }),
            "loadqueue" => OnUi(() =>
            {
                // loadqueue <index>|url1;url2;url3
                var p = arg.Split('|', 2);
                var urls = p[1].Split(';', StringSplitOptions.RemoveEmptyEntries);
                var q = urls.Select((u, i) => new MediaRef { Url = u, Title = $"Bölüm {i + 1}", Kind = MediaKind.Episode, Season = 1, Episode = i + 1 }).ToList();
                int idx = int.Parse(p[0]);
                S().Load(q[idx], q, idx);
                return "OK";
            }),
            "play" => OnUi(() => { S().Play(); return "OK"; }),
            "pause" => OnUi(() => { S().Pause(); return "OK"; }),
            "toggle" => OnUi(() => { S().TogglePause(); return "OK"; }),
            "seek" => OnUi(() => { S().Seek(long.Parse(arg)); return "OK"; }),
            "stop" => OnUi(() => { S().Stop(); return "OK"; }),
            "next" => OnUi(() => { S().Next(); return "OK"; }),
            "prev" => OnUi(() => { S().Previous(); return "OK"; }),
            "hostonly" => OnUi(() => { S().SetHostOnly(arg == "1"); return "OK"; }),
            "chat" => OnUi(() => { S().SendChat(arg); return "OK"; }),
            "lanhost" => OnUi(() => { _w.AutomationLanHost(int.Parse(arg)); return "OK"; }),
            "lanjoin" => OnUiAsync(async () => { await _w.AutomationLanJoin(arg); return "OK"; }),
            "leave" => OnUi(() => { _w.AutomationLeave(); return "OK"; }),
            "profile" => OnUi(() => { _w.AutomationSelectProfileAndLoad(arg); return "OK"; }),
            "playlib" => OnUi(() => { var p = arg.Split(' '); _w.AutomationPlayFirst(p[0], int.Parse(p[1])); return "OK"; }),
            "playseries" => OnUiAsync(async () => { var p = arg.Split(' '); await _w.AutomationPlaySeries(int.Parse(p[0]), int.Parse(p[1])); return "OK"; }),
            "page" => OnUi(() => { _w.AutomationShowPage(arg); return "OK"; }),
            "detail" => OnUi(() => { var p = arg.Split(' '); _w.AutomationOpenDetail(p[0], int.Parse(p[1])); return "OK"; }),
            "browse" => OnUi(() => { _w.AutomationBrowse(); return "OK"; }),
            "party" => OnUi(() => { _w.AutomationParty(arg != "0"); return "OK"; }),
            "steam" => OnUi(() => JsonSerializer.Serialize(new { initialized = SteamService.IsInitialized, name = SteamService.IsInitialized ? SteamService.LocalName : null, error = SteamService.InitError })),
            "steamhost" => OnUiAsync(async () => { await _w.AutomationSteamHost(); return _w.TransportForTests.SessionCode; }),
            "steamjoin" => OnUiAsync(async () => { await _w.AutomationSteamJoin(ulong.Parse(arg)); return _w.TransportForTests.Kind; }),
            "steamjoincode" => OnUiAsync(async () => { await _w.AutomationSteamJoinCode(arg); return _w.TransportForTests.Kind + "|" + _w.TransportForTests.SessionCode; }),
            "steamfind" => OnUiAsync(async () => (await SteamLobbyTransport.FindByCodeAsync(arg)).ToString()),
            "profiles" => OnUi(() => { _w.OpenProfiles(); return "OK"; }),
            "closedialogs" => OnUi(() => { _w.CloseModal(null); return "OK"; }),
            "fullscreen" => OnUi(() => { _w.AutomationToggleFullscreen(); return "OK"; }),
            "screenshot" => OnUiAsync(async () =>
            {
                await Task.Delay(500);
                var size = _w.ClientSize;
                var scale = _w.RenderScaling;
                var px = new PixelSize(Math.Max(1, (int)(size.Width * scale)), Math.Max(1, (int)(size.Height * scale)));
                using var rtb = new RenderTargetBitmap(px, new Vector(96 * scale, 96 * scale));
                rtb.Render(_w);
                rtb.Save(arg);
                return "OK";
            }),
            "state" => OnUi(() =>
            {
                var st = S().State;
                var p = _w.PlayerForTests;
                List<string> chats; lock (_chatLog) chats = _chatLog.ToList();
                var lib = _w.CurrentLibrary;
                return JsonSerializer.Serialize(new
                {
                    transport = _w.TransportForTests.Kind,
                    code = _w.TransportForTests.SessionCode,
                    isAuthority = S().IsAuthority,
                    members = _w.TransportForTests.Members.Select(m => m.Name).ToArray(),
                    session = new { url = st.Media?.Url, title = st.Media?.Title, playing = st.Playing, stopped = st.Stopped, pos = st.PositionMs, seq = st.Seq, st.QueueIndex, st.QueueCount, st.NextTitle, st.HostOnly, st.LastActionBy, st.LastAction },
                    player = new { url = p.CurrentUrl, status = p.Status.ToString(), pos = p.PositionMs, len = p.LengthMs, error = p.LastError },
                    chat = chats,
                    library = lib == null ? null : new { live = lib.Live.Count, movies = lib.Movies.Count, series = lib.Series.Count },
                    libStatus = _w.LibStatusText,
                    nowPlaying = _w.NowPlayingText,
                    ui = new { playerVisible = _w.PlayerVisibleForTests, framesShown = _w.FramesShownForTests, modal = _w.ModalOpen }
                });
            }),
            "youtube" => OnUiAsync(async () => await _w.PlayYouTubeAsync(arg) ? "OK" : "ERR youtube"),
            "camtest" => OnUi(() => { _w.StartTestCamera(); return "OK"; }),
            "camon" => OnUiAsync(async () => await _w.StartCameraAsync(arg.Length == 0 ? null : arg) ? "OK" : "ERR camera"),
            "camoff" => OnUi(() => { _w.StopCamera(notify: true); return "OK"; }),
            "voicetest" => OnUi(() => { _w.AutomationVoiceTest(arg == "1"); return "OK"; }),
            "devices" => Task.Run(() => JsonSerializer.Serialize(new { mics = SteamWatchTogether.Voice.AudioDevices.Microphones(), speakers = SteamWatchTogether.Voice.AudioDevices.Speakers(), cameras = SteamWatchTogether.Video.Cameras.List() })),
            "media" => OnUi(() => _w.AutomationMediaState()),
            "tracks" => OnUi(() => _w.AutomationTracks()),
            "tracksmenu" => OnUi(() => _w.AutomationTracksMenu()),
            "tracksclick" => OnUi(() => { var p = arg.Split(' '); return _w.AutomationTracksClick(int.Parse(p[0]), int.Parse(p[1])); }),
            "tracksraw" => OnUiAsync(async () => { var p = arg.Split(' '); return await _w.AutomationTracksRaw(int.Parse(p[0]), int.Parse(p[1])); }),
            "subfile" => OnUi(() => { _w.AutomationAddSubtitle(arg); return "OK"; }),
            "devsettings" => OnUi(() => { _ = _w.OpenDeviceSettingsAsync(); return "OK"; }),
            "quit" => OnUi(() => { _w.Close(); return "OK"; }),
            _ => Task.FromResult("ERR unknown command")
        };
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }
}
