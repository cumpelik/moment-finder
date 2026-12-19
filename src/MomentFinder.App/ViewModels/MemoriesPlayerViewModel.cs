using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MomentFinder.App.Video;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.Memories;

namespace MomentFinder.App.ViewModels;

/// <summary>
/// One of the two pictures of the memories show, lying over each other: one is on screen while the other gets the
/// next shot ready behind it, then they change places with a fade. A photo is a bitmap; a video plays into the
/// same picture through the stage's own player.
/// </summary>
public sealed partial class MemoriesStage : ObservableObject
{
    [ObservableProperty] private IImage? _picture;
    /// <summary>The size the picture is shown in (a video's pixels may be wider than tall), before it is turned.</summary>
    [ObservableProperty] private double _pictureWidth = 16;
    [ObservableProperty] private double _pictureHeight = 9;
    /// <summary>How the user turned the item.</summary>
    [ObservableProperty] private int _rotation;
    [ObservableProperty] private double _opacity;
    /// <summary>The one coming in lies over the one going out.</summary>
    [ObservableProperty] private int _zIndex;

    /// <summary>A video's picture got new pixels: the image has to be drawn again.</summary>
    public event Action? FrameUpdated;

    internal VideoPlayer? Video;
    internal Shot? Shot;
    internal bool Ready;
    /// <summary>Which preparation is going on: a late answer of an older one is ignored.</summary>
    internal int Version;
    /// <summary>The video played to its end (its last picture stays).</summary>
    internal bool Ended;

    internal void RaiseFrame() => FrameUpdated?.Invoke();
}

/// <summary>
/// Plays the shots of Memories one after another without a gap: the next one is always prepared behind the current
/// one (a photo decoded, a video opened and standing on its first picture), and the two change places with a short
/// fade. It never shows a wait: a shot that is not ready in time (a file still coming from the cloud) lets the
/// current one stay a little longer, then another one plays in its place and it comes right after (PlayQueue).
/// </summary>
public sealed partial class MemoriesPlayerViewModel : ObservableObject, IDisposable
{
    /// <summary>How long the current shot stays past its end for a next one that is nearly ready.</summary>
    private const int HoldMs = 2500;
    /// <summary>Waiting this long with nothing to show instead is said (a small line, the picture stays).</summary>
    private const int SayWaitMs = 6000;
    /// <summary>The very first shot: said sooner, there is no picture to look at yet.</summary>
    private const int SayFirstWaitMs = 1500;
    /// <summary>A file on this computer that is still not ready after this long will not be: left out.</summary>
    private const int GiveUpMs = 15000;
    public const int FadeMs = 450;

    private readonly IReadOnlyList<Shot> _shots;
    private readonly PlayQueue<Shot> _queue;
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _tick;
    private readonly Stopwatch _clock = new();
    private readonly Stopwatch _late = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly HashSet<long> _fetching = [];
    private MemoriesStage _front;
    private MemoriesStage _back;
    /// <summary>The shot on screen.</summary>
    private Shot? _current;
    /// <summary>The shot that comes on screen the moment it is ready (another one in place of a late one, or asked for by the user).</summary>
    private Shot? _awaiting;
    /// <summary>What the stage behind should hold.</summary>
    private Shot? _wanted;
    /// <summary>The stage behind is still fading out: it takes its next shot after that.</summary>
    private bool _fading;
    private bool _disposed;

    public MemoriesStage StageA { get; } = new();
    public MemoriesStage StageB { get; } = new();

    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _caption = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _counter = "";
    /// <summary>Said small over the picture when there is nothing to go on with yet (the cloud is slow).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))] private string _notice = "";
    public bool HasNotice => Notice.Length > 0;
    [ObservableProperty] private int _volume;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _canGoBack;

    /// <summary>The picture is decoded for this size.</summary>
    public PixelSize ScreenSize { get; set; } = new(1920, 1080);

    public event Action? CloseRequested;
    /// <summary>The shot on screen in the ordinary viewer (who is who, turning, the bucket): its number among the shots.</summary>
    public event Action<int>? ViewerRequested;

    /// <summary>The shots that were left out: they did not come in time or could not be opened.</summary>
    public IReadOnlyList<Shot> LeftOut => _queue.Dropped;

    /// <param name="musicFolder">A folder with music to play under the show; null: none.</param>
    /// <param name="musicOn">The music plays from the start (the user's choice of the last time).</param>
    public MemoriesPlayerViewModel(IReadOnlyList<Shot> shots, MainViewModel main, string? musicFolder = null, bool musicOn = true,
        int balance = MusicBalance.Default)
    {
        _musicFolder = musicFolder;
        _musicOn = musicOn;
        _balance = balance;
        HasMusic = musicFolder != null;
        _shots = shots;
        // A view of a 360 video is made while the show plays (a minute or so): it comes later, never left out for it.
        _queue = new PlayQueue<Shot>(shots, s => s.Is360);
        _main = main;
        _views = main.Views360;
        _prepare360 = main.Memories.Prepare360;
        _volume = main.Volume;
        _front = StageA;
        _back = StageB;
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Normal, (_, _) => Tick());
        _tick.Stop();
    }

    public void Start()
    {
        _late.Restart();
        _wanted = _queue.Next;
        EnsureBack();
        _tick.Start();
        Log($"start {_shots.Count} shots");
        if (_shots.Any(s => s.Is360)) _ = MakeViewsAsync();
    }

    // ---- the views of 360 videos ----

    private readonly Views360 _views;
    private readonly bool _prepare360;
    /// <summary>Views that could not be made: not tried again in this show.</summary>
    private readonly HashSet<Shot> _noView = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The views of the 360 shots are made one after another in the order they come, while the show plays the rest;
    /// kept, so the next show and a video made of them take them at once.
    /// </summary>
    private async Task MakeViewsAsync()
    {
        while (!_disposed)
        {
            var next = (_awaiting is { Is360: true } a && !_noView.Contains(a) && !Quick(a) ? [a] : _queue.Ahead(int.MaxValue))
                .FirstOrDefault(s => s.Is360 && !_noView.Contains(s) && !Quick(s));
            if (next == null)
            {
                // Everything made (or Previous brings back one that is): looked at again in a while.
                try { await Task.Delay(1000, _closing.Token); } catch (OperationCanceledException) { return; }
                if (_queue.IsDone) return;
                continue;
            }
            try
            {
                await _views.GetAsync(next.Item, MovieShot.Of(next), _prepare360, null, _closing.Token);
                Log($"view made: {next.Item.FileName} {next.StartMs}");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (e is MovieException or IOException or RcloneException or InvalidOperationException)
            {
                Log($"no view of {next.Item.FileName}: {e.Message}");
                _noView.Add(next);
                Dispatcher.UIThread.Post(() => _queue.Drop(next));
            }
        }
    }

    /// <summary>What the waiting is for, when it is a view of a 360 video being made.</summary>
    private string? Making(Shot shot) =>
        shot.Is360 && _views.Progress(shot.Item, MovieShot.Of(shot)) is { } p
            ? $"Preparing the 360 view of {_views.Who(MovieShot.Of(shot))}: {p * 100:0} %"
            : shot.Is360 ? "Preparing the 360 view..." : null;

    // ---- the music under the show ----

    private readonly string? _musicFolder;
    private MusicPlayer? _music;
    private bool _musicAsked;

    /// <summary>A folder with music is set: the bar has its button.</summary>
    public bool HasMusic { get; }
    /// <summary>The music plays (the button in the bar); remembered for the next show.</summary>
    [ObservableProperty] private bool _musicOn;

    /// <summary>Music against the videos' own sound (MusicBalance), the slider in the bar; the same for the videos made.</summary>
    [ObservableProperty] private int _balance;

    partial void OnBalanceChanged(int value)
    {
        _main.Memories.MusicBalance = value;
        ApplyBalance();
    }

    /// <summary>The videos turned down and the music under them as the balance says (only while the music plays).</summary>
    private void ApplyBalance()
    {
        var music = MusicOn && _music != null;
        foreach (var stage in new[] { StageA, StageB })
            stage.Video?.SetGain(music ? MusicBalance.VideoDb(Balance) : 0);
        if (_music != null) _music.UnderDb = MusicBalance.MusicUnderDb(Balance);
    }

    partial void OnMusicOnChanged(bool value)
    {
        _main.Memories.PlayMusic = value;
        ApplyBalance();
        if (!value) _music?.Pause();
        else if (_music != null)
        {
            if (!IsPaused) _music.Resume();
        }
        else if (_current != null) _ = StartMusicAsync();
    }

    /// <summary>
    /// The pieces of the folder in an order of this show's own, started with the first shot. Under a video it is
    /// turned down (every video: whether one has sound is not known before it plays).
    /// </summary>
    private async Task StartMusicAsync()
    {
        if (_musicAsked || _musicFolder == null || !MusicOn) return;
        _musicAsked = true;
        try
        {
            await VideoPlayer.LoadAsync();
            var pieces = await Task.Run(() =>
            {
                var all = MovieRenderer.MusicIn(_musicFolder).ToArray();
                Random.Shared.Shuffle(all);
                return all;
            });
            if (_disposed || pieces.Length == 0 || !VideoPlayer.IsAvailable(out _)) return;
            _music = new MusicPlayer(pieces, IsMuted ? 0 : Volume) { UnderDb = MusicBalance.MusicUnderDb(Balance), IsUnder = _current is { IsVideo: true } };
            _music.Start();
            _ = ListenAsync(pieces);
            ApplyBalance();
            if (IsPaused || !MusicOn) _music.Pause();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            // No libVLC or the folder is away: the show plays without music.
        }
    }

    /// <summary>The beats of the pieces of music, found one after another in the order they play.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<Beat>> _beats = new();

    private async Task ListenAsync(IReadOnlyList<string> pieces)
    {
        foreach (var piece in pieces.Take(30))
        {
            if (_disposed) return;
            try
            {
                _beats[piece] = await Task.Run(() => Beats.OfAsync(piece, 900, _closing.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                _beats[piece] = [];
            }
        }
    }

    /// <summary>How long the shot on screen stays: its own length, moved so the change falls on a beat of the music.</summary>
    private long _lengthMs;
    private bool _changeSet;

    /// <summary>
    /// The length of the shot that just came on screen, so the next one comes on a beat (the middle of the fade on
    /// it, Beats.Best). A view of a 360 video is never longer than it was made, a video never longer than it is.
    /// </summary>
    private long LengthOnBeat(Shot shot)
    {
        if (!MusicOn || _music?.Now is not { } now || !_beats.TryGetValue(now.Piece, out var beats) || beats.Count == 0) return shot.LengthMs;
        var half = FadeMs / 2000.0;
        var length = shot.LengthMs / 1000.0;
        var longest = shot.Is360 ? length
            : shot.IsVideo ? (shot.Item.DurationMs is { } whole ? Math.Min(length + Beats.Reach, (whole - shot.StartMs) / 1000.0 - 0.1) : length)
            : length + Beats.Reach;
        var shortest = Math.Min(length, Math.Max(2, length - Beats.Reach));
        return Beats.Best(beats, now.Seconds + length + half, now.Seconds + shortest + half, now.Seconds + longest + half) is { } beat
            ? (long)Math.Round((beat.Seconds - half - now.Seconds) * 1000)
            : shot.LengthMs;
    }

    // ---- the turn of the next shot ----

    private void Tick()
    {
        if (_disposed) return;
        FetchAhead();
        if (IsPaused) return;
        if (_awaiting != null)
        {
            // Asked for and never ready (a file that opens but shows nothing): the show goes on without it.
            if (StuckSince(_awaiting) >= GiveUpMs) Failed(_back, _awaiting);
            if (Making(_awaiting) is { } making) Notice = making;
            return;
        }
        if (_current != null)
        {
            var left = _lengthMs - _clock.ElapsedMilliseconds;
            var over = _front.Ended || left <= 0;
            if (!over)
            {
                // The change on the beat to the moment, not at the next tick.
                if (left < 100 && !_changeSet)
                {
                    _changeSet = true;
                    DispatcherTimer.RunOnce(() =>
                    {
                        _changeSet = false;
                        Tick();
                    }, TimeSpan.FromMilliseconds(Math.Max(1, left)));
                }
                return;
            }
            if (!_late.IsRunning) _late.Restart();
            if (_queue.IsDone)
            {
                Finish();
                return;
            }
        }
        var waited = _late.ElapsedMilliseconds >= HoldMs;
        var next = _queue.Take(s => ReferenceEquals(_back.Shot, s) && _back.Ready, Quick, waited, out var prepared);
        if (next == null)
        {
            if (_queue.IsDone)
            {
                // The last ones were left out.
                if (_current == null || _late.ElapsedMilliseconds >= HoldMs) Finish();
                return;
            }
            if (_queue.Next is { Is360: true } view && !Quick(view))
            {
                if (_current == null || _late.ElapsedMilliseconds >= 1000) Notice = Making(view) ?? "";
            }
            else if (_queue.Next is { } due && Quick(due))
            {
                if (StuckSince(due) >= GiveUpMs) Failed(_back, due);
            }
            else if (_cloudSilent && _late.ElapsedMilliseconds >= SayWaitMs) Notice = "The cloud does not answer yet. Still trying...";
            else if (_current == null && _late.ElapsedMilliseconds >= SayFirstWaitMs) Notice = "Getting the first one from the cloud...";
            else if (_late.ElapsedMilliseconds >= SayWaitMs) Notice = "Waiting for the next one from the cloud...";
            return;
        }
        if (prepared)
        {
            Swap();
            return;
        }
        // Another one in place of a late one: on screen as soon as it is ready (a moment).
        Log($"in place of a late one: {next.Item.FileName}");
        Await(next);
    }

    private readonly Stopwatch _awaitingFor = new();

    /// <summary>This shot comes on screen the moment the stage behind has it ready.</summary>
    private void Await(Shot shot)
    {
        _awaiting = shot;
        _awaitingFor.Restart();
        _wanted = shot;
        EnsureBack();
        // There already.
        if (!_fading && ReferenceEquals(_back.Shot, shot) && _back.Ready) Swap();
    }

    private Shot? _quickShot;
    private readonly Stopwatch _quickFor = new();

    /// <summary>
    /// How long a shot that should be ready in a moment (Quick) has not become ready: counted from when it became
    /// quick (a view of a 360 video just made, a file just fetched), not from when it was asked for.
    /// </summary>
    private long StuckSince(Shot shot)
    {
        if (!Quick(shot)) return 0;
        if (!ReferenceEquals(_quickShot, shot))
        {
            _quickShot = shot;
            _quickFor.Restart();
        }
        return _quickFor.ElapsedMilliseconds;
    }

    /// <summary>A file on this computer (or fetched from the cloud already) is ready in a moment.</summary>
    private bool Quick(Shot shot) => shot.Is360 ? _views.Ready(shot.Item, MovieShot.Of(shot)) != null : MediaFiles.IsLocal(shot.Item);

    /// <summary>The prepared stage comes on screen over the current one; the one that was on screen is freed after the fade.</summary>
    private void Swap()
    {
        var gap = _late.IsRunning ? _late.ElapsedMilliseconds : 0;
        (_front, _back) = (_back, _front);
        _current = _front.Shot;
        _awaiting = null;
        _late.Reset();
        _front.Ended = false;
        _front.ZIndex = 1;
        _back.ZIndex = 0;
        _front.Opacity = 1;
        if (_front.Shot is { IsVideo: true } && _front.Video is { } video)
        {
            video.Volume = IsMuted ? 0 : Volume;
            if (!IsPaused) video.Resume();
        }
        // The one going out stands still under the fade: its sound ends as the new one's begins.
        if (_back.Shot is { IsVideo: true }) _back.Video?.Pause();
        _clock.Restart();
        if (IsPaused) _clock.Stop();
        Notice = "";
        _cloudSilent = false;
        ShowCaption();
        if (_music != null) _music.IsUnder = _current is { IsVideo: true };
        else _ = StartMusicAsync();
        _lengthMs = _current is { } shown ? LengthOnBeat(shown) : 0;
        if (_current != null && _lengthMs != _current.LengthMs && _music?.Now is { } music)
            Log($"on the beat: {_lengthMs} ms instead of {_current.LengthMs}, the change at {music.Seconds + (_lengthMs + FadeMs / 2) / 1000.0:0.00} s of {Path.GetFileName(music.Piece)}");
        Log($"show {_queue.Position}/{_queue.Count} {_current?.Item.FileName} {(_current?.IsVideo == true ? $"{_current.StartMs}..{_current.EndMs}" : "photo")} late {gap} ms" +
            (_music != null ? $", music {_music.State}" : ""));

        _fading = true;
        _wanted = _queue.Next;
        var gone = _back;
        DispatcherTimer.RunOnce(() =>
        {
            if (_disposed || !ReferenceEquals(gone, _back)) return;
            _fading = false;
            gone.Opacity = 0;
            // What it showed is over: asked for again (the one before), it is prepared anew from its start.
            gone.Shot = null;
            gone.Ready = false;
            EnsureBack();
        }, TimeSpan.FromMilliseconds(FadeMs));
    }

    private void ShowCaption()
    {
        if (_current is not { } shot) return;
        Caption = shot.Item.Taken.ToString("d. M. yyyy");
        Detail = shot.Item.RelPath;
        Counter = $"{_queue.Position} / {_queue.Count}";
        CanGoBack = _queue.CanGoBack;
    }

    private void Finish()
    {
        Log($"end, left out {_queue.Dropped.Count}");
        _tick.Stop();
        CloseRequested?.Invoke();
    }

    // ---- getting the stage behind ready ----

    /// <summary>The stage behind takes the shot wanted on it, unless it holds it already or is still fading out.</summary>
    private void EnsureBack()
    {
        if (_fading || _disposed || ReferenceEquals(_back.Shot, _wanted)) return;
        Prepare(_back, _wanted);
    }

    private void Prepare(MemoriesStage stage, Shot? shot)
    {
        var version = ++stage.Version;
        stage.Shot = shot;
        stage.Ready = false;
        stage.Ended = false;
        stage.Video?.Stop();
        if (shot == null)
        {
            stage.Picture = null;
            return;
        }
        if (shot.IsVideo) _ = PrepareVideoAsync(stage, shot, version);
        else _ = PreparePhotoAsync(stage, shot, version);
    }

    private async Task PreparePhotoAsync(MemoriesStage stage, Shot shot, int version)
    {
        var (w, h) = (ScreenSize.Width, ScreenSize.Height);
        DecodedImage? decoded = null;
        while (true)
        {
            var cloud = false;
            try
            {
                decoded = await Task.Run(async () =>
                    ImageCodec.DecodeForDisplay(await MediaFiles.LocalPathAsync(shot.Item, _closing.Token, waited: true), w, h));
            }
            catch (RcloneException)
            {
                cloud = true;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // A file that does not open: left out below.
            }
            if (_disposed || stage.Version != version) return;
            if (!cloud || !await CloudAgainAsync(stage, shot, version)) break;
        }
        if (_disposed || stage.Version != version) return;
        if (decoded == null)
        {
            Failed(stage, shot);
            return;
        }
        var bitmap = new WriteableBitmap(new PixelSize(decoded.Width, decoded.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bitmap.Lock())
        {
            var rowBytes = decoded.Width * 4;
            for (var y = 0; y < decoded.Height; y++)
                System.Runtime.InteropServices.Marshal.Copy(decoded.Bgra, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
        }
        stage.Rotation = shot.Item.Rotation;
        (stage.PictureWidth, stage.PictureHeight) = (decoded.Width, decoded.Height);
        stage.Picture = bitmap;
        IsReady(stage);
    }

    private async Task PrepareVideoAsync(MemoriesStage stage, Shot shot, int version)
    {
        string? path = null;
        long startMs = shot.StartMs;
        if (shot.Is360)
        {
            // Its view: made already, or as soon as it is (the views are made in order, MakeViewsAsync).
            try
            {
                await VideoPlayer.LoadAsync();
                path = await _views.GetAsync(shot.Item, MovieShot.Of(shot), _prepare360, null, _closing.Token);
                startMs = 0;
            }
            catch (Exception e) when (e is MovieException or IOException or RcloneException or OperationCanceledException or InvalidOperationException)
            {
                // Left out below.
            }
            if (_disposed || stage.Version != version) return;
            if (path == null)
            {
                Failed(stage, shot);
                return;
            }
            stage.Video ??= CreatePlayer(stage);
            stage.Picture = null;
            stage.Rotation = 0;
            stage.Video.Prepare(path, startMs);
            return;
        }
        while (true)
        {
            try
            {
                await VideoPlayer.LoadAsync();
                // On this computer, or read from the cloud as it plays: only the part that plays comes.
                path = await Task.Run(() => MediaFiles.LocalNow(shot.Item)) ?? await _main.Streams.UrlAsync(shot.Item, _closing.Token);
            }
            catch (Exception e) when (e is RcloneException or IOException or OperationCanceledException)
            {
                // No address this time.
            }
            if (_disposed || stage.Version != version) return;
            // No address for a video in the cloud: its gate did not start (a busy line, a busy computer). That is
            // not the video's fault: asked again in a while.
            if (path != null || shot.Item.Remote == null || !await CloudAgainAsync(stage, shot, version)) break;
        }
        if (_disposed || stage.Version != version) return;
        if (path == null || !VideoPlayer.IsAvailable(out _))
        {
            Failed(stage, shot);
            return;
        }
        stage.Video ??= CreatePlayer(stage);
        stage.Picture = null;
        stage.Rotation = shot.Item.Rotation;
        stage.Video.Prepare(path, shot.StartMs);
    }

    /// <summary>How often the cloud is asked again for one shot before it is given up.</summary>
    private const int CloudTries = 40;
    private readonly Dictionary<Shot, int> _cloudTries = new(ReferenceEqualityComparer.Instance);
    /// <summary>The cloud did not answer for a shot: said in the notice while nothing else can play.</summary>
    private bool _cloudSilent;

    /// <summary>
    /// The cloud did not give a shot (its gate did not start, the download broke): waits a few seconds and says
    /// whether to ask again. A cloud that does not answer for a moment must not empty the whole show: the shots
    /// stay in their order and the show waits (or plays what is on this computer meanwhile).
    /// </summary>
    private async Task<bool> CloudAgainAsync(MemoriesStage stage, Shot shot, int version)
    {
        var tries = _cloudTries.GetValueOrDefault(shot) + 1;
        _cloudTries[shot] = tries;
        if (tries > CloudTries) return false;
        _cloudSilent = true;
        Log($"the cloud did not give {shot.Item.FileName}, try {tries}");
        try
        {
            await Task.Delay(3000, _closing.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        return !_disposed && stage.Version == version;
    }

    /// <summary>A video read from the cloud that broke off is opened once more before it is left out.</summary>
    private readonly HashSet<Shot> _reopened = new(ReferenceEqualityComparer.Instance);

    private VideoPlayer CreatePlayer(MemoriesStage stage)
    {
        var video = new VideoPlayer();
        if (MusicOn && _music != null) video.SetGain(MusicBalance.VideoDb(Balance));
        video.FrameUpdated += () =>
        {
            if (video.Frame is not { } frame) return;
            if (!ReferenceEquals(stage.Picture, frame))
            {
                (stage.PictureWidth, stage.PictureHeight) = (frame.PixelSize.Width * video.PixelAspect, frame.PixelSize.Height);
                stage.Picture = frame;
            }
            stage.RaiseFrame();
        };
        video.Started += () =>
        {
            if (stage.Shot is { IsVideo: true } && !stage.Ready) IsReady(stage);
        };
        video.Ended += () =>
        {
            if (stage.Shot is { IsVideo: true }) stage.Ended = true;
        };
        video.Failed += () =>
        {
            if (stage.Shot is not { IsVideo: true } shot) return;
            // Being prepared from the cloud and the stream broke: once more, from the gate as it is now.
            if (ReferenceEquals(stage, _back) && shot.Item.Remote != null && _reopened.Add(shot))
            {
                Log($"the stream of {shot.Item.FileName} broke, opened again");
                var version = ++stage.Version;
                stage.Ready = false;
                _ = PrepareVideoAsync(stage, shot, version);
                return;
            }
            Failed(stage, shot);
        };
        video.BufferingChanged += () =>
        {
            // A video read from the cloud stands still while more of it comes: its time does not run meanwhile.
            if (!ReferenceEquals(stage, _front) || IsPaused) return;
            if (video.IsBuffering) _clock.Stop();
            else _clock.Start();
        };
        return video;
    }

    private void IsReady(MemoriesStage stage)
    {
        stage.Ready = true;
        // Waited for: on screen at once.
        if (ReferenceEquals(stage, _back) && ReferenceEquals(_awaiting, stage.Shot)) Swap();
    }

    /// <summary>The shot cannot be shown: left out, and the one after it is prepared.</summary>
    private void Failed(MemoriesStage stage, Shot shot)
    {
        Log($"failed {shot.Item.FileName}");
        _queue.Drop(shot);
        if (ReferenceEquals(stage, _front))
        {
            // It broke while playing (a stream that stopped coming): the next one takes over.
            stage.Ended = true;
            return;
        }
        if (ReferenceEquals(_awaiting, shot))
        {
            _awaiting = null;
            // The current shot's time may be long over: the next one does not wait once more.
            if (_current != null && !_late.IsRunning) _late.Restart();
        }
        stage.Shot = null;
        _wanted = _queue.Next;
        EnsureBack();
    }

    /// <summary>
    /// What comes from the cloud is asked for ahead: the next few photos are fetched, and the gate that serves the
    /// videos is started before the first of them is due.
    /// </summary>
    private void FetchAhead()
    {
        foreach (var shot in _queue.Ahead(4))
        {
            if (shot.Item.Remote == null || !_fetching.Add(shot.Item.Id)) continue;
            var item = shot.Item;
            if (shot.IsVideo)
                _ = Quiet(async () =>
                {
                    if (MediaFiles.LocalNow(item) == null) await _main.Streams.UrlAsync(item, _closing.Token);
                });
            else
                _ = Quiet(() => MediaFiles.LocalPathAsync(item, _closing.Token, waited: true));
        }

        static async Task Quiet(Func<Task> work)
        {
            try
            {
                await Task.Run(work);
            }
            catch (Exception e) when (e is RcloneException or IOException or OperationCanceledException)
            {
                // Said when its turn comes and it is still not here.
            }
        }
    }

    // ---- what the user does ----

    [RelayCommand]
    public void TogglePause()
    {
        IsPaused = !IsPaused;
        if (_current == null) return;
        if (IsPaused)
        {
            _clock.Stop();
            if (_current.IsVideo) _front.Video?.Pause();
            _music?.Pause();
        }
        else
        {
            if (!_front.Ended) _clock.Start();
            if (_current.IsVideo && !_front.Ended) _front.Video?.Resume();
            if (MusicOn) _music?.Resume();
        }
    }

    /// <summary>
    /// The next shot now: at once when it is ready, otherwise the moment it is (said at once). Pressed again while
    /// one is being got ready: the one after it.
    /// </summary>
    [RelayCommand]
    public void Next()
    {
        if (_queue.Next is not { } next)
        {
            if (_awaiting == null) Finish();
            return;
        }
        _queue.Skip();
        if (_awaiting == null && ReferenceEquals(_back.Shot, next) && _back.Ready && !_fading)
        {
            Swap();
            return;
        }
        Asked(next);
    }

    [RelayCommand]
    public void Previous()
    {
        if (_awaiting != null)
        {
            // The one asked for is not here yet: back from it.
            if (!_queue.Back()) return;
            _queue.Skip();
        }
        if (!_queue.Back()) return;
        Asked(_queue.Skip()!);
    }

    /// <summary>The user asked for this shot: it comes as soon as it is ready, and until then the bar says so.</summary>
    private void Asked(Shot shot)
    {
        Await(shot);
        if (_awaiting == null) return;
        Counter = $"{_queue.Position} / {_queue.Count}";
        Notice = "Getting it ready...";
        Log($"asked for {shot.Item.FileName}");
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    /// <summary>The shot on screen in the ordinary viewer: who is who, turning it, the bucket.</summary>
    [RelayCommand]
    private void OpenInViewer()
    {
        if (_current is not { } shot) return;
        var index = 0;
        for (var i = 0; i < _shots.Count; i++)
            if (ReferenceEquals(_shots[i], shot)) index = i;
        ViewerRequested?.Invoke(index);
    }

    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    public void ChangeVolume(int by) => Volume = Math.Clamp(Volume + by, 0, 100);

    partial void OnVolumeChanged(int value)
    {
        if (value > 0 && IsMuted) IsMuted = false;
        ApplyVolume();
        _main.SaveVolume(value);
    }

    partial void OnIsMutedChanged(bool value) => ApplyVolume();

    private void ApplyVolume()
    {
        if (_front.Video is { } video && _current is { IsVideo: true }) video.Volume = IsMuted ? 0 : Volume;
        if (_music != null) _music.Volume = IsMuted ? 0 : Volume;
    }

    // ---- measuring (set MEMORIES_LOG to a file: when each shot came on screen and how late) ----

    private static readonly string? LogPath = Environment.GetEnvironmentVariable("MEMORIES_LOG");
    private static readonly Stopwatch LogClock = Stopwatch.StartNew();

    private static void Log(string line)
    {
        if (LogPath == null) return;
        try
        {
            File.AppendAllText(LogPath, $"{LogClock.ElapsedMilliseconds,8} {line}\n");
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tick.Stop();
        _closing.Cancel();
        StageA.Video?.Dispose();
        StageB.Video?.Dispose();
        _music?.Dispose();
    }
}
