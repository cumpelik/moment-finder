using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using MomentFinder.Analysis;
using MomentFinder.App.Services;
using MomentFinder.Cloud;
using MomentFinder.Library;

namespace MomentFinder.App.ViewModels;

/// <summary>One kind of background work in the list: what it does now or what waits, with its own Pause.</summary>
public sealed partial class WorkRow(WorkStage stage, MaterialIconKind icon, string title, bool canPause) : ObservableObject
{
    public WorkStage Stage { get; } = stage;
    public MaterialIconKind Icon { get; } = icon;
    public string Title { get; } = title;
    public bool CanPause { get; } = canPause;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private double _percent;
    /// <summary>False while there is no count (reading a folder, who is who): the bar moves anyway.</summary>
    [ObservableProperty] private bool _progressKnown;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PauseText), nameof(PauseTip))] private bool _paused;
    /// <summary>Something did not go: it shows in orange.</summary>
    [ObservableProperty] private bool _attention;
    /// <summary>Where the waiting photos are, one folder a line, the fullest first.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFolders), nameof(FoldersTitle))] private List<FolderLine> _folders = [];
    public bool HasFolders => Folders.Count > 0;
    public string FoldersTitle => Folders.Count == 1 ? "In this folder:" : $"In {Folders.Count:N0} folders, the fullest first:";

    /// <summary>A new list only when it changed: the list keeps where it was scrolled to.</summary>
    public void ShowFolders(List<FolderLine> folders)
    {
        if (!folders.SequenceEqual(Folders)) Folders = folders;
    }
    public string PauseText => Paused ? "Continue" : "Pause";
    public string PauseTip => Paused ? "Lets it go on" : "Holds it back until you let it go on; the rest goes on meanwhile and gets done sooner";
}

/// <summary>A folder with how many wait in it.</summary>
public sealed record FolderLine(string Place, string Count);

/// <summary>A line of the history.</summary>
public sealed record HistoryRow(long Id, string When, string Title, string Took, bool Problem);

/// <summary>
/// Everything MomentFinder does in the background, in one list: what runs now, what comes next (in its order, with
/// how much and about how long), and what was done before. Each kind of work can be paused by itself, so the
/// others get done sooner. The status bar shows the short form of it.
/// </summary>
public sealed partial class ActivityViewModel : ObservableObject
{
    private readonly LibraryHost _host;
    private readonly DispatcherTimer _refresh;
    private readonly DispatcherTimer _tick;
    private readonly WorkRow _shared = new(WorkStage.Shared, MaterialIconKind.AccountMultipleOutline, "Taking what the other computers made", false);
    private readonly WorkRow _reading = new(WorkStage.Reading, MaterialIconKind.FolderSearchOutline, "Reading the folders", true);
    private readonly WorkRow _prepare = new(WorkStage.Prepare, MaterialIconKind.Popcorn, "Preparing folders for watching", true);
    private readonly WorkRow _thumbs = new(WorkStage.Thumbnails, MaterialIconKind.ImageMultipleOutline, "Making thumbnails", true);
    private readonly WorkRow _search = new(WorkStage.Search, MaterialIconKind.TextSearch, "Learning what is in the pictures, for the search", true);
    private readonly WorkRow _people = new(WorkStage.People, MaterialIconKind.AccountSearchOutline, "Looking for people in the pictures", true);
    private readonly WorkRow _matching = new(WorkStage.Matching, MaterialIconKind.AccountCheckOutline, "Working out who is who", true);
    private readonly WorkRow _videos360 = new(WorkStage.Videos360, MaterialIconKind.Panorama, "Preparing 360 videos for smooth playing", true);
    private readonly WorkRow _jobs = new(WorkStage.CloudJobs, MaterialIconKind.CloudUploadOutline, "Uploads and changes in the cloud", true);
    private readonly WorkRow _backups = new(WorkStage.Backups, MaterialIconKind.CloudSyncOutline, "Backups to the cloud", true);
    private readonly WorkRow _sync = new(WorkStage.Sync, MaterialIconKind.SwapHorizontal, "Exchange with the other computers", true);
    private readonly WorkRow _movies = new(WorkStage.Movies, MaterialIconKind.MovieOpenPlayOutline, "Making videos", true);
    public CloudJobsViewModel Jobs { get; }
    /// <summary>The movies being made of the shots of Memories.</summary>
    public MovieJobsViewModel Movies { get; }

    /// <summary>Running now.</summary>
    public ObservableCollection<WorkRow> Now { get; } = [];
    /// <summary>Waiting, in the order it comes, and what is paused.</summary>
    public ObservableCollection<WorkRow> Next { get; } = [];
    /// <summary>The cloud's work that is not running now: it goes on its own schedule, it does not wait for the pictures.</summary>
    public ObservableCollection<WorkRow> Alongside { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];
    [ObservableProperty] private bool _hasNow;
    [ObservableProperty] private bool _hasNext;
    [ObservableProperty] private bool _hasAlongside;
    [ObservableProperty] private bool _hasHistory;

    /// <summary>The short form for the status bar: how much runs, how much is paused.</summary>
    [ObservableProperty] private string _summary = "All work";
    /// <summary>Everything is paused (the button at the bottom left shows Continue).</summary>
    [ObservableProperty] private bool _allPaused;
    /// <summary>The user paused something: said in the status bar, so it is not forgotten.</summary>
    [ObservableProperty] private bool _somePaused;

    private IndexerStatus _status = new(IndexerPhase.Idle, "", 0, 0, false);
    private string _indexerTail = "";
    private string _mirrorRunning = "";
    private string _syncSaid = "";
    private PendingWork? _pending;
    /// <summary>Made by another computer already and in the cloud, not here yet.</summary>
    private int _sharedLeft;
    private List<PendingFolder> _folders = [];
    private Dictionary<WorkStage, double?> _rates = [];
    private (bool Any, DateTimeOffset? NextFolders, DateTimeOffset? NextLibrary, string Attention) _backupPlan;
    private bool _syncEnabled;

    // How fast the running step goes: a few samples over the last minutes (for "about 3 min left").
    private WorkStage _stage;
    private DateTime _stageStarted;
    private readonly Queue<(DateTime At, int Done)> _samples = new();

    public ActivityViewModel(LibraryHost host, CloudJobsViewModel jobs, MovieJobsViewModel movies)
    {
        _host = host;
        Jobs = jobs;
        Movies = movies;
        movies.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MovieJobsViewModel.StatusText) or nameof(MovieJobsViewModel.Busy) or nameof(MovieJobsViewModel.Attention)
                or nameof(MovieJobsViewModel.Percent)) Update();
        };
        // Every few seconds while the list is open; now and then for the status bar's short form.
        _refresh = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => _ = ReadAsync());
        _refresh.Start();
        // The time so far goes on, and the estimate grows, also while one long item gives no news (a cloud video).
        _tick = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) =>
        {
            if (_status.Phase == IndexerPhase.Idle || _status.Total == 0) return;
            Tail(DateTime.UtcNow);
            Update();
            IndexerTextChanged?.Invoke(IndexerText);
        });
        _tick.Start();
        _ = ReadAsync();
        jobs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CloudJobsViewModel.StatusText) or nameof(CloudJobsViewModel.Busy) or nameof(CloudJobsViewModel.Attention)) Update();
        };
        host.Mirrors.StatusChanged += text => Dispatcher.UIThread.Post(() =>
        {
            _mirrorRunning = text;
            Update();
        });
        host.Sync.StatusChanged += text => Dispatcher.UIThread.Post(() =>
        {
            _syncSaid = text;
            Update();
        });
        host.Activity.Added += () => Dispatcher.UIThread.Post(() =>
        {
            if (_watching) _ = ReadAsync();
        });
        Update();
    }

    /// <summary>
    /// The indexer said what it does: the line for the status bar (what, how far, how long so far, about how long
    /// left), and the list follows.
    /// </summary>
    public string OnIndexer(IndexerStatus st)
    {
        _status = st;
        var now = DateTime.UtcNow;
        var stage = st.Phase == IndexerPhase.Idle ? WorkStage.None : st.Stage;
        if (stage != _stage || st.Paused)
        {
            _stage = stage;
            _stageStarted = now;
            _samples.Clear();
        }
        if (st.Total > 0 && st.Phase != IndexerPhase.Idle) _samples.Enqueue((now, st.Done));
        Tail(now);
        Update();
        return IndexerText;
    }

    /// <summary>The indexer's line for the status bar, kept current between its messages too.</summary>
    public event Action<string>? IndexerTextChanged;

    private string IndexerText => _indexerTail.Length == 0 ? _status.Message : $"{_status.Message} {_indexerTail}";

    /// <summary>How far, how long so far and about how long left, as of now.</summary>
    private void Tail(DateTime now)
    {
        var st = _status;
        _indexerTail = "";
        if (st.Total == 0 || st.Phase == IndexerPhase.Idle || _samples.Count == 0) return;
        while (_samples.Count > 2 && now - _samples.Peek().At > TimeSpan.FromMinutes(3)) _samples.Dequeue();
        var tail = $"{st.Done:N0} / {st.Total:N0}";
        var elapsed = now - _stageStarted;
        if (elapsed > TimeSpan.FromSeconds(5)) tail += $"  ·  {Format.Span(elapsed)} so far";
        // An estimate once there is something to measure: a few items over at least 10 s.
        var (firstAt, firstDone) = _samples.Peek();
        var span = (now - firstAt).TotalSeconds;
        var made = st.Done - firstDone;
        if (span >= 10 && made >= 3) tail += $"  ·  about {Format.Span(TimeSpan.FromSeconds((st.Total - st.Done) / (made / span)))} left";
        _indexerTail = tail;
    }

    private bool _watching;

    /// <summary>The list is open: the counts of what waits and the history are read now and every few seconds while it is.</summary>
    public void Watch(bool on)
    {
        _watching = on;
        _refresh.Interval = TimeSpan.FromSeconds(on ? 3 : 30);
        if (on) _ = ReadAsync();
    }

    private bool _readingCounts;

    /// <summary>What waits (counts from the library, the backups' times) and the history. Read off the window's thread.</summary>
    private async Task ReadAsync()
    {
        if (_readingCounts) return;
        _readingCounts = true;
        try
        {
            var (pending, left, folders, rates, plan, sync, history) = await Task.Run(() =>
            {
                var pending = _host.Repo.Pending(Indexer.AnalysisVersion, _host.Sync.Enabled ? _host.Db.Device.Id : null);
                var left = _host.Sync.Enabled ? _host.Sync.Content.Left() : 0;
                // Only while the list is open: it is shown nowhere else.
                var folders = _watching ? _host.Repo.PendingFolders(Indexer.AnalysisVersion) : new List<PendingFolder>();
                _prepared = _host.Prepared.States();
                _sourceNames = _host.Repo.ListSources().ToDictionary(s => s.Id, s => s.Name);
                var rates = Indexer.Steps.ToDictionary(s => s, _host.Activity.SecondsPerItem);
                var mirrors = _host.Cloud.Mirrors();
                var gone = mirrors.Sum(m => m.Gone);
                var failed = mirrors.Count(m => !m.Enabled || m.LastResult is { } r && r != "OK");
                var shared = _host.Sync.Enabled;
                var nextFolders = mirrors.Where(m => m.Enabled && m.LastRunAt != null)
                    .Select(m => (DateTimeOffset?)DateTimeOffset.FromUnixTimeMilliseconds(m.LastRunAt!.Value).AddHours(Cloud.MirrorScheduler.FolderHours)).Min();
                DateTimeOffset? nextLibrary = null;
                if (!shared && _host.Cloud.BackupCloud != null)
                    nextLibrary = (_host.Cloud.Backup.LastAt ?? DateTimeOffset.UtcNow).AddHours(_host.Mirrors.IntervalHours);
                var attention = gone > 0 ? $"{gone:N0} {(gone == 1 ? "file deleted here is" : "files deleted here are")} still in the cloud: click the orange cloud of the folder."
                    : failed > 0 ? "A backup needs a look: click the orange cloud of the folder." : "";
                var plan = (mirrors.Count > 0 || nextLibrary != null, nextFolders, nextLibrary, attention);
                var history = _watching ? _host.Activity.Recent(200) : null;
                return (pending, left, folders, rates, plan, shared, history);
            });
            _pending = pending;
            _sharedLeft = left;
            _folders = folders;
            _rates = rates;
            _backupPlan = plan;
            _syncEnabled = sync;
            if (history != null) ShowHistory(history);
            Update();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // The library is busy or closing: read again at the next tick.
        }
        finally
        {
            _readingCounts = false;
        }
    }

    private void ShowHistory(List<ActivityEntry> entries)
    {
        if (History.Count == entries.Count && (entries.Count == 0 || History[0].Id == entries[0].Id)) return;
        History.Clear();
        foreach (var e in entries)
            History.Add(new HistoryRow(e.Id, When(e.EndedAt), e.Title, e.Seconds >= 1 ? Format.Span(TimeSpan.FromSeconds(e.Seconds)) : "", e.Problem));
        HasHistory = History.Count > 0;
    }

    private static string When(long ms)
    {
        var t = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
        return t.Date == DateTime.Today ? t.ToString("H:mm", CultureInfo.CurrentCulture)
            : t.Date == DateTime.Today.AddDays(-1) ? "Yesterday " + t.ToString("H:mm", CultureInfo.CurrentCulture)
            : t.ToString("d. M. H:mm", CultureInfo.CurrentCulture);
    }

    private static string Items(long n) => n == 1 ? "1 photo or video waits" : $"{n:N0} photos and videos wait";

    /// <summary>About how long the waiting items take, from how long they took the last times (nothing when not known yet).</summary>
    /// <summary>How far the folders prepared for watching are (read with the counts).</summary>
    private List<PreparedState> _prepared = [];
    private Dictionary<long, string> _sourceNames = [];

    private string PlaceOf(FolderRef f)
    {
        var source = _sourceNames.GetValueOrDefault(f.SourceId, "");
        return f.Folder.Length == 0 ? source : $"{source} / {f.Folder.Replace("/", " / ")}";
    }

    /// <summary>What the folders prepared for watching still wait for, and why it stands still if it does.</summary>
    private string PrepareWaits()
    {
        var left = _prepared.Where(s => !s.Done).ToList();
        if (left.Count == 0) return "";
        var count = left.Sum(s => s.Total - s.Ready - s.Failed);
        var text = $"{count:N0} photos and videos of {(left.Count == 1 ? "1 folder" : $"{left.Count} folders")} wait, " +
                   $"about {Cloud.Rclone.SizeText(left.Sum(s => s.BytesLeft))} to download.";
        return _host.Indexer.PrepareProblem is { Length: > 0 } problem ? $"{problem} {text}" : text;
    }

    private string About(WorkStage stage, long n) =>
        _rates.GetValueOrDefault(stage) is { } perItem && n > 0 ? $", about {Format.Span(TimeSpan.FromSeconds(perItem * n))}" : "";

    /// <summary>What is looked for here, and what comes from another computer of the library (never found twice).</summary>
    private string PeopleWait(long here, long another) =>
        string.Join(" ", new[]
        {
            here > 0 ? Items(here) + About(WorkStage.People, here) + "." : "",
            another > 0 ? $"The people of {(another == 1 ? "1 photo or video" : $"{another:N0} photos and videos")} come from another computer of the library: " +
                          "it found them already or is looking for them now." : "",
        }.Where(s => s.Length > 0));

    /// <summary>Where they wait: every folder with some of them, the fullest first.</summary>
    private List<FolderLine> Where(Func<PendingFolder, long> count) =>
        _folders.Select(f => (f.Place, Count: count(f))).Where(f => f.Count > 0)
            .OrderByDescending(f => f.Count).ThenBy(f => f.Place, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => new FolderLine(f.Place, f.Count.ToString("N0", CultureInfo.CurrentCulture))).ToList();

    private static string At(DateTimeOffset t) =>
        t <= DateTimeOffset.UtcNow ? "soon" : "at " + t.LocalDateTime.ToString("H:mm", CultureInfo.CurrentCulture);

    /// <summary>The rows as things are now, each in Now or Next (or out of the list when it has nothing).</summary>
    private void Update()
    {
        var indexer = _host.Indexer;
        var current = _status.Phase == IndexerPhase.Idle ? WorkStage.None : _status.Stage;
        foreach (var row in new[] { _reading, _prepare, _thumbs, _search, _people, _matching, _videos360 })
            row.Paused = indexer.Paused || indexer.IsPaused(row.Stage);
        _shared.Paused = indexer.Paused;
        _jobs.Paused = _host.Jobs.Paused;
        _backups.Paused = _host.Mirrors.Paused;
        _sync.Paused = _host.Sync.Paused;
        _movies.Paused = _host.Movies.Paused;

        var now = new List<WorkRow>();
        var next = new List<WorkRow>();
        void Running(WorkRow row)
        {
            // The title says what the step is: the line under it says how far, and what else the message adds.
            var message = _status.Message;
            // "Who is who: saving the names" under the title Working out who is who: only the step.
            const string whoIsWho = "Who is who: ";
            if (message.StartsWith(whoIsWho, StringComparison.Ordinal) && message.Length > whoIsWho.Length)
                message = char.ToUpperInvariant(message[whoIsWho.Length]) + message[(whoIsWho.Length + 1)..];
            if (message.StartsWith(row.Title, StringComparison.Ordinal) && _indexerTail.Length > 0)
            {
                var more = message[row.Title.Length..].TrimStart(',', ' ');
                row.Detail = more.Length == 0 ? _indexerTail : $"{_indexerTail}  \u00b7  {char.ToUpperInvariant(more[0])}{more[1..]}";
            }
            else row.Detail = _indexerTail.Length == 0 ? message : $"{message} {_indexerTail}";
            row.ProgressKnown = _status.Total > 0;
            row.Percent = _status.Total > 0 ? 100.0 * _status.Done / _status.Total : 0;
            row.Attention = false;
            now.Add(row);
        }
        var beside = new List<WorkRow>();
        void Waiting(WorkRow row, string text, bool attention = false)
        {
            row.Detail = row.Paused ? "Paused." + (text.Length > 0 ? " " + text : "") : text;
            row.Attention = attention;
            (row.Stage is WorkStage.CloudJobs or WorkStage.Backups or WorkStage.Sync or WorkStage.Movies ? beside : next).Add(row);
        }

        var p = _pending;
        if (current == WorkStage.Shared) Running(_shared);
        // Not gone from the list before all of it is here.
        else if (_sharedLeft > 0)
        {
            var interrupted = _host.Sync.Content.Interrupted;
            Waiting(_shared, $"{Items(_sharedLeft)} for it. " + (interrupted ? "The cloud did not answer; it is tried again every minute." : "It goes on by itself."), interrupted);
        }
        foreach (var row in new[] { _reading, _prepare, _thumbs, _search, _people, _matching, _videos360 })
        {
            // Where its photos and videos are, also while it runs: a long step shows where it still has to go.
            row.ShowFolders(row.Stage switch
            {
                WorkStage.Reading when !indexer.ReadingWaits && p is { Listed: > 0 } => Where(f => f.Listed),
                WorkStage.Thumbnails when p is { Thumbnails: > 0 } => Where(f => f.Thumbnails),
                WorkStage.Search when indexer.HasSearch && p is { Search: > 0 } => Where(f => f.Search),
                WorkStage.People when indexer.HasPeople && p is { People: > 0 } => Where(f => f.People),
                WorkStage.Prepare => _prepared.Where(s => !s.Done).Select(s => new FolderLine(PlaceOf(s.Place),
                    $"{s.Total - s.Ready - s.Failed:N0}  ·  {Cloud.Rclone.SizeText(s.BytesLeft)}")).ToList(),
                _ => [],
            });
            if (current == row.Stage && !row.Paused)
            {
                Running(row);
                // Standing still for want of space says so.
                if (row == _prepare && indexer.PrepareProblem.Length > 0) row.Attention = true;
                continue;
            }
            var waits = row.Stage switch
            {
                WorkStage.Reading => indexer.ReadingWaits ? "Folders wait to be read: the ones that changed, or were asked for."
                    : p is { Listed: > 0 } ? $"{p.Listed:N0} files of folders in the cloud are known from the list and wait to be read." : "",
                WorkStage.Thumbnails => p is { Thumbnails: > 0 } ? Items(p.Thumbnails) + About(row.Stage, p.Thumbnails) + "." : "",
                WorkStage.Search => indexer.HasSearch && p is { Search: > 0 } ? Items(p.Search) + About(row.Stage, p.Search) + "." : "",
                WorkStage.People => indexer.HasPeople && p is { People: > 0 } ? PeopleWait(p.People - p.PeopleFromAnother, p.PeopleFromAnother) : "",
                WorkStage.Matching => indexer.MatchingWaits ? "Once the people are looked for, all the photos are matched to the names." : "",
                WorkStage.Prepare => PrepareWaits(),
                _ => "",
            };
            // A paused step with nothing to do holds nothing back: it shows again when work comes for it. The 360
            // copies are not counted ahead, so once paused they stay in sight with their Continue.
            if (waits.Length > 0 || row.Stage == WorkStage.Videos360 && indexer.IsPaused(row.Stage))
                Waiting(row, waits, row == _prepare && indexer.PrepareProblem.Length > 0);
        }

        // The cloud's work goes beside the pictures'.
        var jobsOpen = Jobs.Rows.Count(r => r.CanStop);
        if (Jobs.Busy && !_jobs.Paused)
        {
            _jobs.Detail = Jobs.StatusText;
            _jobs.Percent = Jobs.Percent;
            _jobs.ProgressKnown = Jobs.Percent > 0;
            _jobs.Attention = false;
            now.Add(_jobs);
        }
        else if (jobsOpen > 0 || Jobs.Attention)
            Waiting(_jobs, Jobs.Attention ? Jobs.AttentionText : jobsOpen > 0 ? Jobs.StatusText : "", Jobs.Attention);

        // Movies asked for are made beside everything else too.
        if (Movies.Busy && !_movies.Paused)
        {
            _movies.Detail = Movies.StatusText;
            _movies.Percent = Movies.Percent;
            _movies.ProgressKnown = Movies.ProgressKnown;
            _movies.Attention = false;
            now.Add(_movies);
        }
        else if (Movies.OpenCount > 0 || Movies.Attention)
            Waiting(_movies, Movies.Attention ? Movies.AttentionText : Movies.StatusText, Movies.Attention);

        if (_mirrorRunning.Length > 0 && !_backups.Paused)
        {
            _backups.Detail = _mirrorRunning;
            var percent = System.Text.RegularExpressions.Regex.Match(_mirrorRunning, @": (\d+)% \(");
            _backups.ProgressKnown = percent.Success;
            _backups.Percent = percent.Success ? int.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            _backups.Attention = false;
            now.Add(_backups);
        }
        else if (_backupPlan.Any)
        {
            var parts = new List<string>();
            if (_backupPlan.Attention.Length > 0) parts.Add(_backupPlan.Attention);
            if (_backupPlan.NextFolders is { } folders) parts.Add($"The backed up folders are compared with the cloud every hour, next {At(folders)}.");
            if (_backupPlan.NextLibrary is { } library) parts.Add($"The library itself is backed up next {At(library)}.");
            Waiting(_backups, string.Join(" ", parts), _backupPlan.Attention.Length > 0);
        }

        if (_syncEnabled && !_sync.Paused && _host.Sync.CatchingUp is { } catchUp)
        {
            _sync.Detail = $"Changes made while this computer was off: {catchUp.Done:N0} of {catchUp.Total:N0}. New folders show as they come.";
            _sync.ProgressKnown = true;
            _sync.Percent = 100.0 * catchUp.Done / catchUp.Total;
            _sync.Attention = false;
            now.Add(_sync);
        }
        else if (_syncEnabled)
        {
            var error = _host.Sync.LastError;
            var last = _host.Sync.LastSync is { } at ? $" The last one at {at.LocalDateTime.ToString("H:mm", CultureInfo.CurrentCulture)}." : "";
            // The unreachable storage says by itself that it is tried again.
            Waiting(_sync, error != null ? "The changes could not be exchanged: " + error.Split('\n')[0].Trim() + (error == Rclone.UnreachableText ? "" : " Tried again every minute.")
                : "Every minute, and a few seconds after a change made here." + last + (_syncSaid.Length > 0 ? $" {_syncSaid}." : ""), error != null);
        }

        Place(Now, now);
        Place(Next, next);
        Place(Alongside, beside);
        HasNow = Now.Count > 0;
        HasNext = Next.Count > 0;
        HasAlongside = Alongside.Count > 0;

        AllPaused = indexer.Paused && _host.Mirrors.Paused && _host.Jobs.Paused && _host.Sync.Paused && _host.Movies.Paused;
        // Counted the way the list shows them: what has nothing to do is not in it, paused or not.
        var paused = next.Concat(beside).Count(r => r.Paused);
        SomePaused = paused > 0 && !AllPaused;
        var running = now.Count;
        Summary = AllPaused ? "All work is paused"
            : running == 0 && paused == 0 ? "All work"
            : string.Join(", ", new[] { running > 0 ? $"{running} running" : "", paused > 0 ? $"{paused} paused" : "" }.Where(s => s.Length > 0));
    }

    /// <summary>The list made like this, touching only what changed (a Pause button under the mouse stays where it is).</summary>
    private static void Place(ObservableCollection<WorkRow> list, List<WorkRow> rows)
    {
        if (list.SequenceEqual(rows)) return;
        for (var i = list.Count - 1; i >= 0; i--)
            if (!rows.Contains(list[i])) list.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            var at = list.IndexOf(rows[i]);
            if (at == i) continue;
            if (at >= 0) list.Move(at, i);
            else list.Insert(i, rows[i]);
        }
    }

    [RelayCommand]
    private void TogglePause(WorkRow row)
    {
        var pause = !row.Paused;
        var indexer = _host.Indexer;
        switch (row.Stage)
        {
            case WorkStage.CloudJobs:
                _host.Jobs.Paused = pause;
                break;
            case WorkStage.Backups:
                _host.Mirrors.Paused = pause;
                break;
            case WorkStage.Sync:
                _host.Sync.Paused = pause;
                if (!pause) _host.Sync.Wake();
                break;
            case WorkStage.Movies:
                _host.Movies.Paused = pause;
                break;
            default:
                // All of it was paused and this one goes on: the other steps stay paused, each by itself.
                if (!pause && indexer.Paused)
                {
                    foreach (var step in Indexer.Steps) indexer.Pause(step, true);
                    indexer.Paused = false;
                }
                indexer.Pause(row.Stage, pause);
                break;
        }
        Update();
        if (_watching) _ = ReadAsync();
    }

    /// <summary>The button at the bottom left: everything paused, or everything going on again (also what was paused by itself).</summary>
    public void ToggleAll()
    {
        var pause = !AllPaused;
        if (!pause)
            foreach (var step in Indexer.Steps)
                _host.Indexer.Pause(step, false);
        _host.Indexer.Paused = _host.Mirrors.Paused = _host.Jobs.Paused = _host.Sync.Paused = _host.Movies.Paused = pause;
        if (!pause) _host.Sync.Wake();
        Update();
    }
}
