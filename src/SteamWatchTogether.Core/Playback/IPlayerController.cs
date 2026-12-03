using SteamWatchTogether.Sync;

namespace SteamWatchTogether.Playback;

public enum PlayerStatus { Idle, Opening, Buffering, Playing, Paused, Stopped, Ended, Error }

public interface IPlayerController
{
    string? CurrentUrl { get; }
    long PositionMs { get; }
    long LengthMs { get; }
    PlayerStatus Status { get; }
    /// <summary>Konum güvenilir mi (açılıyor/arabellekte değil)?</summary>
    bool IsSeekable { get; }

    void Load(MediaRef media, long startMs, bool paused);
    void Play();
    void Pause();
    void Stop();
    void Seek(long ms);

    event Action? Ended;
    event Action<string>? Error;
}
