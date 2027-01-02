using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using VlcMedia = LibVLCSharp.Shared.Media;

namespace MomentFinder.App.Video;

/// <summary>
/// libVLC decodes (any codec, hardware accelerated, with audio) and hands frames to a WriteableBitmap, so the
/// video is an ordinary Avalonia image: overlays work, no native window, same code on Windows, Linux and macOS.
/// Frames larger than MaxWidth x MaxHeight are scaled down by libVLC (4K would only cost copying).
/// Commands (play, stop, pause, seek) run one after another on a thread of this player: libVLC may block for a
/// while (stopping, switching videos) and the window must stay responsive. The window's thread never asks libVLC
/// anything either: the time, the length and whether it plays are kept here as libVLC reports them (asking takes
/// the lock that stopping a video holds, so every switch of videos froze the window for as long as the stop took).
/// </summary>
public sealed class VideoPlayer : IDisposable
{
    private const int MaxWidth = 2560;
    private const int MaxHeight = 1440;

    private static LibVLC? _libVlc;
    private static string? _initError;

    private readonly MediaPlayer _player;
    private readonly object _frameLock = new();
    // Kept in fields: libVLC calls them from its threads, the GC must not collect the delegates.
    private readonly MediaPlayer.LibVLCVideoFormatCb _formatCb;
    private readonly MediaPlayer.LibVLCVideoCleanupCb _cleanupCb;
    private readonly MediaPlayer.LibVLCVideoLockCb _lockCb;
    private readonly MediaPlayer.LibVLCVideoDisplayCb _displayCb;

    private IntPtr _buffer;
    private int _width, _height;
    /// <summary>The size libVLC offered before it was scaled down (coded: a few rows more than are seen, 1088 for 1080).</summary>
    private int _offeredWidth, _offeredHeight;
    /// <summary>The part of the buffer that is picture; known from the video's track once its first frame came.</summary>
    private int _shownWidth, _shownHeight;
    private bool _shapeKnown;
    private byte[] _latest = [];
    /// <summary>The picture libVLC hands over is read into this one, which then becomes _latest (and the other way).</summary>
    private byte[] _incoming = [];
    private bool _frameDirty;
    private bool _uiUpdatePosted;
    private VlcMedia? _media;

    /// <summary>The current frame; a new bitmap when the video size changes.</summary>
    public WriteableBitmap? Frame { get; private set; }

    /// <summary>
    /// How much wider than tall a pixel of Frame is meant to be shown: 1 mostly; 4/3 for a camcorder's 1440 x 1080
    /// that is a 16:9 picture (libVLC hands the stored pixels, not the shape they are shown in).
    /// </summary>
    public double PixelAspect { get; private set; } = 1;

    /// <summary>On the UI thread, after Frame got new pixels (the Image has to be invalidated).</summary>
    public event Action? FrameUpdated;
    /// <summary>On the UI thread.</summary>
    public event Action? Ended;
    /// <summary>On the UI thread: the first frame of the video just started is on screen.</summary>
    public event Action? Started;
    /// <summary>On the UI thread: libVLC could not open the video, or lost it while playing (a stream that stopped coming).</summary>
    public event Action? Failed;

    private readonly object _queueLock = new();
    /// <summary>
    /// The commands, and the thread that runs them. A thread of its own, not the shared pool: with the pool busy
    /// (the library being analyzed, people matched) a pause waited seconds for a free thread.
    /// </summary>
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _commands = [];
    /// <summary>A video was asked to play and has not shown a frame yet.</summary>
    private volatile bool _starting;
    /// <summary>Which Play a frame belongs to: the last frames of the previous video are not the new one starting.</summary>
    private int _requested;
    private volatile int _active;
    private int _frameOf;

    /// <summary>
    /// Dispose was called: its command is the last in the queue. A command after it would reach a libVLC player
    /// that is gone, which is not an exception but a crash of the whole application (a frame posted to the window
    /// just before, asking to pause).
    /// </summary>
    private volatile bool _closed;

    /// <summary>Runs a libVLC command after the ones before it, off the UI thread. Nothing after Dispose.</summary>
    private void Run(Action command)
    {
        lock (_queueLock)
        {
            if (_closed) return;
            Enqueue(command);
        }
    }

    /// <summary>Under _queueLock.</summary>
    private void Enqueue(Action command) => _commands.Add(command);

    /// <summary>The player's thread: the commands in their order, and between them the video's time while one is open.</summary>
    private void Work()
    {
        while (!_commands.IsCompleted)
        {
            if (_commands.TryTake(out var command, _open ? ClockEveryMs : Timeout.Infinite))
            {
                try
                {
                    command();
                }
                catch (Exception e) when (e is VLCException or ObjectDisposedException)
                {
                    // A command for a player that is going away.
                }
            }
            ReadClock();
        }
    }

    private const int ClockEveryMs = 40;

    /// <summary>A video was asked to play and not to stop since: its time is read.</summary>
    private volatile bool _open;

    private readonly object _clockLock = new();
    /// <summary>The time libVLC reported last, and when it did (it reports a few times a second). Under _clockLock.</summary>
    private long _timeMs;
    private long _timeAt;
    private long _lengthMs;
    /// <summary>Plays, as the window knows it: what was asked last (pause, play on) until libVLC reports.</summary>
    private volatile bool _playing;
    /// <summary>Plays, as libVLC reported last: the video's time goes on between its reports.</summary>
    private volatile bool _moving;

    /// <summary>
    /// On the player's thread. While the video plays, libVLC says its time itself (OnTime); paused it says nothing,
    /// though a jump or a step by one frame moves the time.
    /// </summary>
    private void ReadClock()
    {
        // Not of a video that is on its way out while the next one waits in the queue.
        if (_closed || !_open || _active != _requested) return;
        try
        {
            var time = _player.Time;
            var length = _player.Length;
            if (_active != _requested) return;
            OnTime(time);
            if (length > 0) Volatile.Write(ref _lengthMs, length);
        }
        catch (Exception e) when (e is VLCException or ObjectDisposedException)
        {
            // Going away.
        }
    }

    private void OnTime(long time)
    {
        lock (_clockLock)
        {
            if (time == _timeMs) return;
            _timeMs = time;
            _timeAt = System.Diagnostics.Stopwatch.GetTimestamp();
            // A report while the video stands says where it stands.
            if (!_moving) _pausedAt = 0;
        }
    }

    /// <summary>When libVLC said the video is paused (0: not just now). Under _clockLock.</summary>
    private long _pausedAt;

    /// <summary>
    /// libVLC reports the pause when it is asked for; the pictures on their way still show, each at its time. Over
    /// these, the clock goes on.
    /// </summary>
    private static readonly TimeSpan LastPictures = TimeSpan.FromMilliseconds(150);

    private void OnPaused()
    {
        lock (_clockLock) _pausedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _playing = _moving = false;
    }

    /// <summary>
    /// The video's time now: the last report plus the time since, at the playing speed (libVLC reports a few times
    /// a second, a picture comes every few hundredths). Exact says it is that; a picture that comes while the video
    /// stands (after a jump, a step by one frame) has only the last report, which may be from before the jump.
    /// </summary>
    private (long TimeMs, bool Exact) ClockNow()
    {
        lock (_clockLock)
        {
            var moving = _moving || _pausedAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_pausedAt) < LastPictures;
            if (!moving || _timeMs <= 0) return (_timeMs, false);
            return (_timeMs + (long)Math.Min(1000, System.Diagnostics.Stopwatch.GetElapsedTime(_timeAt).TotalMilliseconds * _rate), true);
        }
    }

    private static readonly Lazy<Task> Loading = new(() => Task.Run(() => IsAvailable(out _)));

    /// <summary>
    /// Loads libVLC in the background. The first load scans its codec plugins: on Windows that takes seconds
    /// (and the antivirus looks at each one), so it is started with the app and never waited for on the UI thread.
    /// </summary>
    public static Task LoadAsync() => Loading.Value;

    public static bool IsLoaded => _libVlc != null || _initError != null;

    /// <summary>The one libVLC of the application, once loaded: for what plays beside the videos (the show's music).</summary>
    internal static LibVLC? Shared => _libVlc;

    public static bool IsAvailable(out string? error)
    {
        if (_libVlc == null && _initError == null)
        {
            try
            {
                Core.Initialize();
                _libVlc = new LibVLC("--no-video-title-show", "--quiet", "--no-osd");
            }
            catch (Exception e)
            {
                _initError = OperatingSystem.IsLinux()
                    ? "Video needs libVLC: install the package vlc (or libvlc5 and vlc-plugin-base)."
                    : "Video playback cannot start: " + e.Message;
            }
        }
        error = _initError;
        return _libVlc != null;
    }

    public VideoPlayer()
    {
        if (!IsAvailable(out var error)) throw new InvalidOperationException(error);
        _player = new MediaPlayer(_libVlc!);
        _formatCb = OnFormat;
        _cleanupCb = OnCleanup;
        _lockCb = OnLock;
        _displayCb = OnDisplay;
        _player.SetVideoFormatCallbacks(_formatCb, _cleanupCb);
        _player.SetVideoCallbacks(_lockCb, null, _displayCb);
        _player.TimeChanged += (_, e) =>
        {
            if (_active == _requested) OnTime(e.Time);
        };
        _player.LengthChanged += (_, e) =>
        {
            if (_active == _requested && e.Length > 0) Volatile.Write(ref _lengthMs, e.Length);
        };
        // Of the video asked for now: the one before it still reports (it stopped, it ended) while the next one
        // is on its way in, and that would say of the new one that it stands.
        _player.Playing += (_, _) =>
        {
            if (_active != _requested) return;
            _moving = true;
            // Not one that is to stand on its first picture: it plays only until that picture is there.
            _playing = !_pauseOnFrame && !_standOnFirst;
        };
        _player.Paused += (_, _) =>
        {
            if (_active == _requested) OnPaused();
        };
        _player.Stopped += (_, _) =>
        {
            if (_active == _requested) _playing = _moving = false;
        };
        new Thread(Work) { IsBackground = true, Name = "MomentFinder video commands", Priority = ThreadPriority.AboveNormal }.Start();
        _player.EndReached += (_, _) =>
        {
            // The end of a video left a moment ago is not the end of the one asked for now.
            var of = _active;
            if (of != _requested) return;
            _ended = true;
            _playing = _moving = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (of == _requested && !_closed) Ended?.Invoke();
            });
        };
        _player.Buffering += (_, e) =>
        {
            var buffering = _streamed && e.Cache < 100;
            if (buffering == _buffering) return;
            _buffering = buffering;
            Dispatcher.UIThread.Post(() => BufferingChanged?.Invoke());
        };
        _player.EncounteredError += (_, _) =>
        {
            var of = _active;
            if (of == _requested) _playing = _moving = false;
            Dispatcher.UIThread.Post(() =>
            {
                // Of the video asked for now, not of one left a moment ago.
                if (of == _requested && !_closed) Failed?.Invoke();
            });
        };
    }

    /// <summary>Frames go to RawFrame (for the 360 view) instead of the Frame bitmap.</summary>
    public bool RawFrames { get; init; }
    /// <summary>Raw BGRA pixels of a new frame, on the UI thread; the array is reused, copy what is needed.</summary>
    public event Action<byte[], int, int>? RawFrame;

    // As libVLC reported them last (see the class): asking it from the window's thread may wait for a video to stop.
    public bool IsPlaying => !_closed && _playing;
    /// <summary>Played to the end: libVLC reports no time any more.</summary>
    public bool IsEnded => _ended;
    public long TimeMs
    {
        get
        {
            if (_closed) return 0;
            lock (_clockLock) return _timeMs;
        }
    }
    public long LengthMs => _closed ? 0 : Volatile.Read(ref _lengthMs);

    /// <summary>
    /// The video's time of the picture now in Frame (or handed to RawFrame), -1 before the first one. What is drawn
    /// over the picture (who is who) belongs to this time, not to the time it is drawn at: with the computer busy
    /// a picture shows late, or libVLC leaves pictures out, and a box placed by the clock ran ahead of its person.
    /// It also holds for the picture a paused video stands on. On the UI thread.
    /// </summary>
    public long FrameTimeMs { get; private set; } = -1;
    /// <summary>FrameTimeMs is the picture's own time (see ClockNow); otherwise TimeMs says more.</summary>
    public bool FrameTimeExact { get; private set; }
    private long _latestTimeMs;
    private bool _latestExact;

    private volatile bool _streamed;
    private volatile bool _buffering;
    /// <summary>
    /// A video read from the cloud as it plays stands still because more of it has to come first (at its start,
    /// after a jump, on a slow line). Never true for a file.
    /// </summary>
    public bool IsBuffering => _buffering;
    /// <summary>On the UI thread: IsBuffering changed.</summary>
    public event Action? BufferingChanged;

    private string? _path;
    /// <summary>The video played to its end: libVLC ignores a seek then, the video has to be opened again.</summary>
    private volatile bool _ended;

    public void Play(string path, long startMs) => Open(path, startMs, paused: false);

    /// <summary>
    /// Opens a video ahead of its turn: it stands on its first picture at startMs, silent, until Resume. Started
    /// says the picture is there. For a show that goes from one video to the next without a gap.
    /// </summary>
    public void Prepare(string path, long startMs) => Open(path, startMs, paused: true);

    /// <summary>A prepared or paused video plays on (a prepared one with its sound from now).</summary>
    public void Resume()
    {
        _standOnFirst = false;
        _standing = false;
        _playing = true;
        Run(() =>
        {
            if (_silent)
            {
                _silent = false;
                var sound = _player.AudioTrackDescription.FirstOrDefault(t => t.Id >= 0);
                if (sound.Id >= 0) _player.SetAudioTrack(sound.Id);
            }
            _player.SetPause(false);
        });
    }

    /// <summary>Opened by Prepare and not resumed yet: no sound is chosen.</summary>
    private volatile bool _silent;
    /// <summary>Opened by Prepare: paused the moment its first picture arrives.</summary>
    private volatile bool _standOnFirst;
    /// <summary>Paused on that first picture, until Resume.</summary>
    private volatile bool _standing;

    private void Open(string path, long startMs, bool paused)
    {
        _path = path;
        _ended = false;
        var old = _media;
        // An address, not a file: a video of a cloud folder, read from the gate on this computer as it plays.
        // (libVLC's own choices for a network stream are kept: its buffer of a second, its demuxers. Its MP4 demuxer
        // reads up to 15 s ahead of a video without sound before it starts, which the other one, ffmpeg's, does not;
        // but that one starts every ordinary video seconds later.)
        var stream = _streamed = path.StartsWith("http://", StringComparison.Ordinal);
        _buffering = false;
        var media = _media = new VlcMedia(_libVlc!, path, stream ? FromType.FromLocation : FromType.FromPath);
        if (startMs > 0)
            media.AddOption(":start-time=" + (startMs / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Opened ahead: it stands on its first picture (paused from where the picture arrives, OnDisplay), and with
        // no sound chosen until Resume, as the sound of a video starts before its first picture shows.
        // (libVLC's own start-paused shows no picture at all through these callbacks, also not frame by frame.)
        if (paused) media.AddOption(":audio-track=1000");
        _silent = paused;
        _standOnFirst = paused;
        _standing = false;
        _starting = true;
        _pauseOnFrame = false;
        var generation = ++_requested;
        // Of the new video from here on: nothing known yet.
        lock (_clockLock) (_timeMs, _pausedAt) = (0, 0);
        Volatile.Write(ref _lengthMs, 0);
        FrameTimeMs = -1;
        FrameTimeExact = false;
        // Plays from now, as the window sees it: while libVLC opened the video (a moment, seconds on a busy
        // computer) the window showed "paused", and a press of space then meant "play", so the video went on.
        _playing = !paused;
        _moving = false;
        _open = true;
        Run(() =>
        {
            // Stopped first: frames of the previous video still on their way would count as the new one starting
            // (a wrong picture under the new boxes, and the pause meant for the new first frame hitting nothing).
            if (_player.IsPlaying || _player.State is VLCState.Paused or VLCState.Ended or VLCState.Opening or VLCState.Buffering)
                _player.Stop();
            _active = generation;
            _player.Play(media);
            _player.SetRate(_rate);
            old?.Dispose();
        });
    }

    /// <summary>
    /// Pause, or play on (a video that played to its end again from its start). It says what is wanted, it does not
    /// flip: pressed twice because the first press seemed lost, a flip paused the video and played it on again.
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (paused)
        {
            Pause();
            return;
        }
        _pauseOnFrame = false;
        _playing = true;
        var media = _media;
        Run(() =>
        {
            if (_player.State == VLCState.Ended && media != null)
            {
                _player.Stop();
                _player.Play(media);
            }
            else
            {
                _player.SetPause(false);
            }
        });
    }

    private volatile bool _pauseOnFrame;
    private float _rate = 1;

    /// <summary>Playback speed (0.1 to 2): slow motion for looking at a technique. Kept for the next videos.</summary>
    public float Rate
    {
        get => _rate;
        set
        {
            _rate = value;
            Run(() => _player.SetRate(value));
        }
    }

    /// <summary>One frame further, while paused.</summary>
    public void NextFrame()
    {
        Run(_player.NextFrame);
    }

    /// <summary>Pauses now, or on the first frame of a video that is just starting (not before, the picture would stay black).</summary>
    public void Pause()
    {
        _playing = false;
        if (_starting) _pauseOnFrame = true;
        else Run(() => _player.SetPause(true));
    }

    public void Seek(long ms)
    {
        if (_ended && _path != null)
        {
            // After the end: open it again at that moment and stand there, like a seek on a paused video.
            Play(_path, Math.Max(0, ms));
            _pauseOnFrame = true;
            _playing = false;
            return;
        }
        Run(() =>
        {
            if (_player.IsSeekable) _player.Time = Math.Max(0, ms);
        });
    }

    private int _volume = 100;

    public int Volume
    {
        get => _closed ? 0 : _volume;
        set
        {
            var volume = _volume = Math.Clamp(value, 0, 100);
            Run(() => _player.Volume = volume);
        }
    }

    private Equalizer? _gain;

    /// <summary>
    /// This player's sound turned down (decibels, -20..0), beside the volume: on Windows libVLC's volume is one for
    /// all players of the application, so music and video are balanced with this.
    /// </summary>
    public void SetGain(double db) => Run(() =>
    {
        _gain ??= new Equalizer();
        _gain.SetPreamp((float)Math.Clamp(db, -20, 20));
        _player.SetEqualizer(_gain);
    });

    /// <summary>In the queue, so a following Play cannot be overtaken.</summary>
    public void Stop()
    {
        _starting = false;
        _pauseOnFrame = false;
        _playing = false;
        _open = false;
        Run(_player.Stop);
    }

    private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        var offeredWidth = (int)width;
        var offeredHeight = (int)height;
        var scale = Math.Min(1.0, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
        width = (uint)Math.Max(2, Math.Round(width * scale));
        height = (uint)Math.Max(2, Math.Round(height * scale));
        Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
        pitches = width * 4;
        lines = height;
        lock (_frameLock)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _width = (int)width;
            _height = (int)height;
            _offeredWidth = offeredWidth;
            _offeredHeight = offeredHeight;
            _shownWidth = _width;
            _shownHeight = _height;
            _shapeKnown = false;
            _buffer = Marshal.AllocHGlobal(_width * _height * 4);
            _latest = new byte[_width * _height * 4];
            _incoming = new byte[_width * _height * 4];
        }
        return 1;
    }

    private void OnCleanup(ref IntPtr opaque)
    {
        lock (_frameLock)
        {
            if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
            _buffer = IntPtr.Zero;
        }
    }

    private IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, _buffer);
        return IntPtr.Zero;
    }

    private void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        lock (_frameLock)
        {
            if (_buffer == IntPtr.Zero) return;
            // Standing on its first picture: libVLC hands the same picture again and again, nothing to copy.
            if (_standing && _active == _requested) return;
            Marshal.Copy(_buffer, _incoming, 0, _incoming.Length);
            var (time, exact) = ClockNow();
            // A video that stands (paused) is handed the picture it stands on again and again: nothing new to show,
            // and the picture keeps the time it came with. Another picture while it stands is a jump or a step.
            if (!exact && _frameOf == _active && _incoming.AsSpan().SequenceEqual(_latest)) return;
            (_latest, _incoming) = (_incoming, _latest);
            (_latestTimeMs, _latestExact) = (time, exact);
            if (_standOnFirst && _active == _requested)
            {
                // From here, not from the window's thread: not a frame later than it has to be.
                _standOnFirst = false;
                _standing = true;
                Run(() => _player.SetPause(true));
            }
            _frameOf = _active;
            _frameDirty = true;
            if (_uiUpdatePosted) return;
            _uiUpdatePosted = true;
        }
        Dispatcher.UIThread.Post(PushFrame, DispatcherPriority.Render);
    }

    private void PushFrame()
    {
        // Posted just before Dispose: the window has let this player go.
        if (_closed) return;
        int frameOf;
        lock (_frameLock)
        {
            _uiUpdatePosted = false;
            if (!_frameDirty || _width == 0) return;
            _frameDirty = false;
            frameOf = _frameOf;
            if (frameOf == _requested) (FrameTimeMs, FrameTimeExact) = (_latestTimeMs, _latestExact);
            if (RawFrames)
                RawFrame?.Invoke(_latest, _width, _height);
            else
            {
            if (!_shapeKnown) ReadShape();
            if (Frame == null || Frame.PixelSize.Width != _shownWidth || Frame.PixelSize.Height != _shownHeight)
                Frame = new WriteableBitmap(new PixelSize(_shownWidth, _shownHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var fb = Frame.Lock();
            var rowBytes = _width * 4;
            if (fb.RowBytes == rowBytes && _shownWidth == _width)
                Marshal.Copy(_latest, 0, fb.Address, _shownWidth * _shownHeight * 4);
            else
                for (var y = 0; y < _shownHeight; y++)
                    Marshal.Copy(_latest, y * rowBytes, fb.Address + y * fb.RowBytes, _shownWidth * 4);
            }
        }
        FrameUpdated?.Invoke();
        if (frameOf != _requested) return;
        if (_starting)
        {
            _starting = false;
            // A new video may start at normal speed: the chosen one again.
            var rate = _rate;
            if (rate != 1) Run(() => _player.SetRate(rate));
            Started?.Invoke();
        }
        if (_pauseOnFrame)
        {
            _pauseOnFrame = false;
            Run(() => _player.SetPause(true));
        }
    }

    /// <summary>
    /// The picture's real shape from the video's track (its size and the shape of its pixels), which libVLC knows
    /// only once the first frame is decoded: the format it offers before that is the stored one. Under _frameLock.
    /// </summary>
    private void ReadShape()
    {
        MediaTrack[] tracks;
        try
        {
            // A new reference to the media playing (the one in _media may be on its way out).
            using var media = _player.Media;
            tracks = media?.Tracks ?? [];
        }
        catch (Exception e) when (e is VLCException or ObjectDisposedException)
        {
            return;
        }
        foreach (var track in tracks)
        {
            if (track.TrackType != TrackType.Video) continue;
            var video = track.Data.Video;
            if (video.Width == 0 || video.Height == 0) continue;
            // A phone video filmed upright: libVLC offers it turned, the track tells the stored size.
            var turned = video.Orientation is VideoOrientation.LeftTop or VideoOrientation.LeftBottom
                or VideoOrientation.RightTop or VideoOrientation.RightBottom;
            var (width, height) = turned ? (video.Height, video.Width) : (video.Width, video.Height);
            // The rows below the picture (a 1080 video is stored in 1088) stay out; the scale of a big video kept.
            // Only a few rows or columns: anything else is not what this is about, the whole buffer is shown.
            if (width <= _offeredWidth && width > _offeredWidth - 16 && height <= _offeredHeight && height > _offeredHeight - 16)
            {
                _shownWidth = Math.Clamp((int)Math.Round(_width * (double)width / _offeredWidth), 2, _width);
                _shownHeight = Math.Clamp((int)Math.Round(_height * (double)height / _offeredHeight), 2, _height);
            }
            PixelAspect = video.SarNum > 0 && video.SarDen > 0
                ? turned ? (double)video.SarDen / video.SarNum : (double)video.SarNum / video.SarDen
                : 1;
            _shapeKnown = true;
            // A new bitmap, also when only the shape of the pixels changed: the view takes the size with a new one.
            Frame = null;
            return;
        }
    }

    public void Dispose()
    {
        var player = _player;
        var media = _media;
        // libVLC must stop before the buffer goes away; after the queued commands, so closing the window is instant.
        lock (_queueLock)
        {
            if (_closed) return;
            _closed = true;
            Enqueue(() =>
            {
                player.Stop();
                player.Dispose();
                media?.Dispose();
                _gain?.Dispose();
            });
            // The player's thread ends after this last command.
            _commands.CompleteAdding();
        }
    }
}
