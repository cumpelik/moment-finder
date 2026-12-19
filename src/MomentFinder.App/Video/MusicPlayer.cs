using LibVLCSharp.Shared;
using VlcMedia = LibVLCSharp.Shared.Media;

namespace MomentFinder.App.Video;

/// <summary>
/// Music under the memories show: the pieces one after another, from the first one again at the end, turned down
/// while a video plays its own sound and back up after it. How loud it is beside the videos is set by its own
/// gain (the equalizer's preamp, which belongs to this player alone), not by the volume: on Windows libVLC's
/// volume is one for all players of the application. Commands run one after another off the window's thread,
/// like the video player's.
/// </summary>
public sealed class MusicPlayer : IDisposable
{
    /// <summary>Decibels: alone (photos) as it is; the start comes up from silence.</summary>
    private const float Alone = 0, Silent = -20;
    /// <summary>While a video plays its sound (MusicBalance.MusicUnderDb).</summary>
    private float _under;

    private readonly MediaPlayer _player;
    private readonly Equalizer _gain = new();
    private readonly IReadOnlyList<string> _pieces;
    private readonly object _queueLock = new();
    private Task _queue = Task.CompletedTask;
    private VlcMedia? _media;
    private int _next;
    private int _failed;
    private float _level = Silent;
    private float _target = Alone;
    private int _ramp;
    private volatile bool _disposed;
    /// <summary>The piece playing (for its beats).</summary>
    private volatile string? _piece;
    private long _lastTime = -1;
    private readonly System.Diagnostics.Stopwatch _sinceTime = new();

    /// <summary>The pieces in the order they play. Needs libVLC loaded (VideoPlayer.IsAvailable).</summary>
    public MusicPlayer(IReadOnlyList<string> pieces, int volume)
    {
        _pieces = pieces;
        _player = new MediaPlayer(VideoPlayer.Shared ?? throw new InvalidOperationException("libVLC is not loaded"));
        _player.Volume = Math.Clamp(volume, 0, 100);
        _gain.SetPreamp(_level);
        _player.SetEqualizer(_gain);
        _player.EndReached += (_, _) => Run(PlayNext);
        // A piece that does not open: the next one (and silence when none does).
        _player.EncounteredError += (_, _) =>
        {
            if (++_failed < _pieces.Count) Run(PlayNext);
        };
        _player.Playing += (_, _) => _failed = 0;
    }

    private void Run(Action command)
    {
        lock (_queueLock)
            _queue = _queue.ContinueWith(_ =>
            {
                if (_disposed) return;
                try
                {
                    command();
                }
                catch (Exception e) when (e is VLCException or ObjectDisposedException)
                {
                    // A command for a player that is going away.
                }
            }, TaskScheduler.Default);
    }

    private void PlayNext()
    {
        if (_pieces.Count == 0) return;
        var old = _media;
        var path = _pieces[_next++ % _pieces.Count];
        var media = _media = new VlcMedia(VideoPlayer.Shared!, path, FromType.FromPath);
        _piece = path;
        _lastTime = -1;
        // Only its sound: a cover picture in the file opens no window.
        media.AddOption(":no-video");
        _player.Play(media);
        old?.Dispose();
    }

    /// <summary>Starts with the first piece, coming up from silence.</summary>
    public void Start()
    {
        Run(PlayNext);
        _ = RampAsync();
    }

    public void Pause() => Run(() => _player.SetPause(true));

    public void Resume() => Run(() => _player.SetPause(false));

    /// <summary>A video plays its own sound: the music goes under it, and comes back when this is false again.</summary>
    public bool IsUnder
    {
        get => _isUnder;
        set
        {
            _isUnder = value;
            _target = value ? _under : Alone;
            _ = RampAsync();
        }
    }

    private bool _isUnder;

    /// <summary>How far the music goes down under a video's sound (decibels, 0 not at all).</summary>
    public double UnderDb
    {
        set
        {
            _under = (float)Math.Clamp(value, -20, 0);
            IsUnder = _isUnder;
        }
    }

    public int Volume
    {
        set => _player.Volume = Math.Clamp(value, 0, 100);
    }

    /// <summary>
    /// The piece playing and how far it is (seconds), for changing the shots on its beat; null when it does not play.
    /// libVLC tells the time in steps: between them it is counted on.
    /// </summary>
    public (string Piece, double Seconds)? Now
    {
        get
        {
            if (_disposed || _piece is not { } piece) return null;
            try
            {
                if (_player.State != VLCState.Playing) return null;
                var time = _player.Time;
                if (time < 0) return null;
                if (time != _lastTime)
                {
                    _lastTime = time;
                    _sinceTime.Restart();
                }
                return (piece, (time + Math.Min(_sinceTime.ElapsedMilliseconds, 1000)) / 1000.0);
            }
            catch (Exception e) when (e is VLCException or ObjectDisposedException)
            {
                return null;
            }
        }
    }

    /// <summary>What it does now, for the show's log.</summary>
    public string State => $"{_player.State} {_player.Time / 1000.0:0.0}s gain {_level:0}";

    /// <summary>The gain moves to where it should be over about half a second, never in one jump.</summary>
    private async Task RampAsync()
    {
        var mine = Interlocked.Increment(ref _ramp);
        while (!_disposed && mine == _ramp && Math.Abs(_level - _target) > 0.01f)
        {
            _level = _level < _target ? Math.Min(_target, _level + 1.5f) : Math.Max(_target, _level - 1.5f);
            var level = _level;
            Run(() =>
            {
                _gain.SetPreamp(level);
                _player.SetEqualizer(_gain);
            });
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        var player = _player;
        var media = _media;
        var gain = _gain;
        // After the queued commands, off the window's thread: closing the show is instant.
        lock (_queueLock)
            _queue = _queue.ContinueWith(_ =>
            {
                try
                {
                    player.Stop();
                    player.Dispose();
                    media?.Dispose();
                    gain.Dispose();
                }
                catch (Exception e) when (e is VLCException or ObjectDisposedException)
                {
                }
            }, TaskScheduler.Default);
        _disposed = true;
    }
}
