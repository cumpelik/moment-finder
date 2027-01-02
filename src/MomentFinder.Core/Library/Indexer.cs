using MomentFinder.Analysis;
using MomentFinder.Media;
using MomentFinder.People;
using MomentFinder.Vectors;

namespace MomentFinder.Library;

public enum IndexerPhase
{
    Idle,
    Scanning,
    Thumbnails,
    Analysis,
    People,
}

/// <summary>What the indexer does now; Stage says which of its steps it is (None while it does nothing).</summary>
public sealed record IndexerStatus(IndexerPhase Phase, string Message, int Done, int Total, bool Paused, WorkStage Stage = WorkStage.None);

/// <summary>
/// Background work after a source is added or rescanned: read new files, make thumbnails, run the image analysis.
/// Runs until everything is done, then waits for the next request. Pausing stops between items.
/// </summary>
public sealed class Indexer : IDisposable
{
    /// <summary>Raised when the pipeline changes so old results must be computed again.</summary>
    /// <summary>2: video frames at their real times (they were half an interval later).</summary>
    public const int AnalysisVersion = 2;
    /// <summary>
    /// 2: a video track keeps its first and last detection. 3: the path of every track (track_box).
    /// 4: video frames at their real times (before, half an interval later than stored).
    /// 5: tracks continue through low confidence views (a fall) and changed poses.
    /// </summary>
    public const int PeopleVersion = 6;

    private readonly AppPaths _paths;
    private readonly MediaRepository _repo;
    private readonly LibraryScanner _scanner;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private volatile bool _scanRequested;
    private volatile bool _paused;
    private Task? _loop;

    private ISceneModel? _sceneModel;
    private IVectorIndex? _sceneIndex;
    private PeopleAnalyzer? _people;
    private IdentityService? _identity;
    private EventBuilder? _events;
    private bool _identityDirty;
    /// <summary>The user named or corrected someone (or the app started): matched again soon, not after all the analysis.</summary>
    private bool _identityWanted;
    private DateTime _lastIdentity = DateTime.MinValue;
    private int _sinceIdentity;

    public event Action<IndexerStatus>? StatusChanged;
    /// <summary>New items in the index or new thumbnails: the grid can refresh.</summary>
    public event Action? LibraryChanged;

    public IndexerStatus Status { get; private set; } = new(IndexerPhase.Idle, "", 0, 0, false);

    public Indexer(AppPaths paths, MediaRepository repo, Cloud.Rclone? rclone = null)
    {
        _paths = paths;
        _repo = repo;
        _scanner = new LibraryScanner(repo, rclone)
        {
            BatchRead = source => MomentFinder.Sync.Catalog.Publish(repo.Db, source.Id),
            VideoStream = (item, ct) => this.VideoStream?.Invoke(item, ct) ?? Task.FromResult<string?>(null),
        };
        _twins = new AnalysisTwin(paths, repo.Db);
    }

    private readonly AnalysisTwin _twins;

    /// <summary>Turns on the image analysis (after the model is downloaded).</summary>
    public void AttachSceneModel(ISceneModel model, IVectorIndex index)
    {
        _sceneModel = model;
        _sceneIndex = index;
        _wake.Release();
    }

    /// <summary>Turns on the people analysis (faces, bodies) and the identity matching.</summary>
    public void AttachPeople(PeopleAnalyzer analyzer, IdentityService identity, EventBuilder events)
    {
        _people = analyzer;
        _identity = identity;
        _events = events;
        _repo.DateByFolderNames();
        events.Rebuild();
        _identityDirty = true;
        _identityWanted = true;
        _wake.Release();
    }

    /// <summary>After the user named or corrected someone: match everything again in the background.</summary>
    public void RequestIdentity()
    {
        _identityDirty = true;
        _identityWanted = true;
        _wake.Release();
    }

    public void Start(bool scanNow)
    {
        _scanRequested = scanNow;
        _loop ??= Task.Run(() => LoopAsync(_stop.Token));
        _wake.Release();
    }

    /// <summary>A source the user's own changes in the cloud are working in now (uploads, moves): not scanned meanwhile.</summary>
    public Func<long, bool>? Busy { get; set; }

    /// <summary>The source being scanned now (its window and its place in the library show how far).</summary>
    public long? ScanningSourceId { get; private set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _scanFailed = new();

    /// <summary>Why the last scan of a source could not read it (the cloud did not answer); null once it was read.</summary>
    public string? ScanFailure(long sourceId) => _scanFailed.TryGetValue(sourceId, out var reason) ? reason : null;

    public void RequestScan()
    {
        _scanRequested = true;
        _wake.Release();
    }

    private readonly HashSet<long> _scanSources = [];
    private readonly HashSet<long> _scanLater = [];

    /// <summary>Scans one source (a folder that changed); the others are not listed again.</summary>
    public void RequestScan(long sourceId)
    {
        lock (_scanSources) _scanSources.Add(sourceId);
        _wake.Release();
    }

    /// <summary>New thumbnails and analyses are processed without a scan.</summary>
    public void Wake() => _wake.Release();

    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            // A 360 copy takes minutes, the first reading of a folder in the cloud hours: pausing stops them now
            // (they go on later from where they were).
            if (value)
            {
                try
                {
                    _proxyCts?.Cancel();
                    _scanCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Just finished by itself.
                }
            }
            Report(Status with { Paused = value });
            if (!value) _wake.Release();
        }
    }

    private void Report(IndexerStatus status)
    {
        Status = status;
        _runs?.Seen(status.Phase == IndexerPhase.Idle ? WorkStage.None : status.Stage, status.Done, status.Total);
        StatusChanged?.Invoke(status);
    }

    private ActivityLog? _log;
    private StageRuns? _runs;

    /// <summary>Where what was done goes for the history (null: not kept, the command line).</summary>
    public ActivityLog? Log
    {
        get => _log;
        set
        {
            _log = value;
            _runs = value == null ? null : new StageRuns(value);
        }
    }

    private string? _lastError;

    // ---- pausing single steps ----

    /// <summary>The steps the user can hold back, so the others (or the cloud) get on sooner.</summary>
    public static readonly WorkStage[] Steps =
        [WorkStage.Reading, WorkStage.Prepare, WorkStage.Thumbnails, WorkStage.Search, WorkStage.People, WorkStage.Matching, WorkStage.Videos360];

    private readonly HashSet<WorkStage> _pausedSteps = [];

    /// <summary>This step is held back by itself (Paused holds back all of them).</summary>
    public bool IsPaused(WorkStage step)
    {
        lock (_pausedSteps) return _pausedSteps.Contains(step);
    }

    /// <summary>
    /// Holds one step back or lets it go on. What it is doing stops after the item it works on (reading a folder and
    /// a 360 copy at once, they go on from where they were), and the next step that has work goes on meanwhile.
    /// </summary>
    public void Pause(WorkStage step, bool paused)
    {
        lock (_pausedSteps)
        {
            if (!(paused ? _pausedSteps.Add(step) : _pausedSteps.Remove(step))) return;
        }
        if (paused)
        {
            try
            {
                if (step == WorkStage.Reading) _scanCts?.Cancel();
                if (step is WorkStage.Videos360 or WorkStage.Prepare) _proxyCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Just finished by itself.
            }
        }
        Report(Status);
        _wake.Release();
    }

    /// <summary>Folders wait to be read (asked for, or left out while files were being put into them).</summary>
    public bool ReadingWaits
    {
        get
        {
            lock (_scanSources) return _scanRequested || _scanSources.Count > 0 || _scanLater.Count > 0;
        }
    }

    /// <summary>The people are matched again once the steps before it are done.</summary>
    public bool MatchingWaits => _identityDirty && _identity != null;

    /// <summary>The search model is there (the step that learns what is in the pictures runs).</summary>
    public bool HasSearch => _sceneModel != null;

    /// <summary>The people models are there.</summary>
    public bool HasPeople => _people != null;

    /// <summary>
    /// Waited for before any work: in a shared library, the first exchange with the other computers (what they made
    /// already is taken, not downloaded and computed again here).
    /// </summary>
    public Func<CancellationToken, Task>? BeforeWork { get; set; }

    private async Task LoopAsync(CancellationToken ct)
    {
        // Nobody waits for any of this: its heavy pieces run below the window and the videos (see BackgroundWork).
        BackgroundWork.Mark();
        // A cache left over the limit (by a version that trimmed only when idle) is trimmed now, not at the first
        // download: files fetched already are analyzed without one, and the disk stayed full.
        try { Cloud.MediaFiles.TrimCache(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (BeforeWork != null)
        {
            Report(new IndexerStatus(IndexerPhase.Scanning, "Taking in what the other computers of the library did", 0, 0, false, WorkStage.Shared));
            try
            {
                await BeforeWork(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Not answered: the work goes on, what is missing is made here.
            }
        }
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await StepAsync(ct))
                {
                    bool held;
                    lock (_pausedSteps) held = _pausedSteps.Count > 0;
                    var waits = _paused ? "" : StillWaits();
                    Report(new IndexerStatus(IndexerPhase.Idle,
                        _paused ? "Paused: press the button on the left to go on"
                        : waits.Length > 0 ? waits + (held ? "; some of the work is paused" : "")
                        : held ? "Everything else is ready; some of the work is paused"
                        : "Everything is ready", 0, 0, _paused));
                    // Everything is analyzed: cloud files fetched for it may leave the cache.
                    Cloud.MediaFiles.TrimCache();
                    Proxy360.Trim();
                    // What another computer made is asked for again by itself, not only when something wakes this up.
                    if (waits.Length > 0) await _wake.WaitAsync(AskAgain, ct);
                    else await _wake.WaitAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Report(new IndexerStatus(IndexerPhase.Idle, "Error: " + e.Message, 0, 0, _paused));
                // Said once, not every ten seconds it is tried again.
                if (e.Message != _lastError) _log?.Add(WorkStage.None, "The work stopped: " + e.Message, DateTimeOffset.UtcNow, TimeSpan.Zero, problem: true);
                _lastError = e.Message;
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    /// <summary>One unit of work; false when there is nothing to do.</summary>
    private async Task<bool> StepAsync(CancellationToken ct)
    {
        if (_paused) return false;
        // What the other computers of the library made already comes first: a whole library of it is here in minutes
        // and can be looked at and searched then. Reading new files from the cloud may take hours.
        if (await SharedBatchAsync(ct)) return true;
        var reading = !IsPaused(WorkStage.Reading);
        if (reading && _scanRequested)
        {
            _scanRequested = false;
            lock (_scanSources) _scanSources.Clear();
            await ScanAllAsync(null, ct);
            return true;
        }
        long[] only = [];
        if (reading)
        {
            lock (_scanSources)
            {
                // Left out of a scan while the user's changes were working in them: read now that those are done.
                _scanSources.UnionWith(_scanLater.Where(id => Busy?.Invoke(id) != true).ToList());
                _scanLater.ExceptWith(_scanSources);
                only = [.. _scanSources];
                _scanSources.Clear();
            }
        }
        if (only.Length > 0)
        {
            await ScanAllAsync(only, ct);
            return true;
        }
        // Named or corrected by the user: matched again between the batches of a long analysis (at most twice a
        // minute, a review gives many answers in a row), so the names show while the library is still being analyzed.
        // A step the user held back is left out: the next one with work goes on meanwhile.
        var matching = !IsPaused(WorkStage.Matching);
        var wanted = matching && _identityWanted && DateTime.UtcNow - _lastIdentity > TimeSpan.FromSeconds(30);
        // What the user asked to be prepared for watching comes first: they want to watch it.
        if (!wanted && (!IsPaused(WorkStage.Prepare) && await PrepareBatchAsync(ct) ||
                        !IsPaused(WorkStage.Thumbnails) && (TwinBatch() || await ThumbnailBatchAsync(ct)) ||
                        !IsPaused(WorkStage.Search) && await AnalysisBatchAsync(ct) ||
                        !IsPaused(WorkStage.People) && await PeopleBatchAsync(ct)))
            return true;
        if (matching && _identityDirty && _identity != null)
        {
            _identityDirty = false;
            _identityWanted = false;
            _sinceIdentity = 0;
            await MatchPeopleAsync(ct);
            return true;
        }
        if (Proxies360 && !IsPaused(WorkStage.Videos360) && await Proxy360BatchAsync(ct)) return true;
        return false;
    }

    /// <summary>
    /// Thumbnails and search data another computer of the shared library made already: taken instead of computed
    /// (set by the host when the library is shared).
    /// </summary>
    public Func<CancellationToken, Task<bool>>? SharedContentBatch { get; set; }

    /// <summary>
    /// A batch of what another computer made is being fetched, and so many photos still wait for it: said while it
    /// comes (it takes a while), with how far it is. Thousands of photos come in minutes.
    /// </summary>
    public void SharedContentComing(int left)
    {
        var total = (int)_repo.Stats(AnalysisVersion).Total;
        Report(new IndexerStatus(IndexerPhase.Thumbnails, "Taking what the other computers of the library made already",
            Math.Max(0, total - left), total, false, WorkStage.Shared));
    }

    /// <summary>How many photos and videos still wait for what another computer made and put into the cloud (set by the host).</summary>
    public Func<int>? SharedLeft { get; set; }

    /// <summary>A little over the minute the taking waits after the storage did not answer.</summary>
    public TimeSpan AskAgain { get; set; } = TimeSpan.FromSeconds(65);

    /// <summary>
    /// Nothing can be done here now, but the library is not complete: what comes from the other computers is not here
    /// yet. Empty when nothing waits. "Everything is ready" was said with thousands of photos still without their people.
    /// </summary>
    private string StillWaits()
    {
        static string Items(long n) => n == 1 ? "1 photo or video" : $"{n:N0} photos and videos";
        if (SharedLeft?.Invoke() is > 0 and var left)
            return $"Not complete yet: what the other computers made of {Items(left)} could not be fetched now, it is tried again every minute";
        if (SharedAs?.Invoke() is { } me && _repo.Pending(AnalysisVersion, me).PeopleFromAnother is > 0 and var people)
            return $"Not complete yet: the people of {Items(people)} are still to come from another computer of the library";
        return "";
    }

    /// <summary>
    /// This computer in a shared library, null when it is not shared: the people another computer found or is looking
    /// for are not looked for here (finding them takes days in a big library).
    /// </summary>
    public Func<string?>? SharedAs { get; set; }

    /// <summary>Says to the other computers that the people of these are being looked for here, or (false) not any more.</summary>
    public Action<IReadOnlyList<MediaItem>, bool>? PeopleClaim { get; set; }

    /// <summary>The people of these came from another computer: who is who is worked out with them too.</summary>
    public void PeopleCame(IReadOnlyList<long> ids)
    {
        _identityDirty = true;
        foreach (var id in ids) PeopleFound?.Invoke(id);
    }

    private async Task<bool> SharedBatchAsync(CancellationToken ct)
    {
        if (SharedContentBatch == null) return false;
        try
        {
            if (!await SharedContentBatch(ct)) return false;
            LibraryChanged?.Invoke();
            return true;
        }
        catch (Cloud.RcloneException)
        {
            return false;
        }
    }

    // ---- folders prepared for watching ----

    /// <summary>The folders the user asked to be prepared for watching (set by the host).</summary>
    public PreparedFolders? Prepared { get; set; }

    /// <summary>Why preparing stands still (the disk is full), or empty.</summary>
    public string PrepareProblem { get; private set; } = "";

    private DateTime _prepareAgainAt;

    /// <summary>
    /// A few photos and videos of the prepared folders brought here (the next ones come while one is worked on): a 360
    /// video gets its playing copy, and a video that has no people looked for yet gets them while it is here.
    /// </summary>
    private async Task<bool> PrepareBatchAsync(CancellationToken ct)
    {
        if (Prepared == null || DateTime.UtcNow < _prepareAgainAt) return false;
        var waiting = Prepared.Waiting();
        if (waiting.Count == 0)
        {
            PrepareProblem = "";
            return false;
        }
        var states = Prepared.States();
        var total = states.Sum(s => s.Total);
        var done = total - waiting.Count;
        var batch = waiting.Take(8).ToList();
        var version = Prepared.Version;
        using var ahead = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fetched = FetchAhead(batch, _ => true, ahead.Token, hurry: true);
        try
        {
            foreach (var (item, i) in batch.Select((item, i) => (item, i)))
            {
                // Paused, or the folders changed (one released): the next batch is made of what is wanted now.
                if (_paused || IsPaused(WorkStage.Prepare) || Prepared.Version != version) break;
                var what = item.IsVideo ? TheVideo(item) : $"the photo {item.RelPath}";
                Report(new IndexerStatus(IndexerPhase.Analysis, "Preparing folders for watching, now " + what, done, total, false, WorkStage.Prepare));
                await fetched[i];
                try
                {
                    await Cloud.MediaFiles.LocalPathAsync(item, ct, hurry: true);
                    if (PreparedFolders.PlaysFromCopy(item))
                    {
                        Report(new IndexerStatus(IndexerPhase.Analysis, $"Preparing folders for watching, now the light playing copy of {item.RelPath}",
                            done, total, false, WorkStage.Prepare));
                        using var copy = _proxyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var made = await Proxy360.GetAsync(item, copy.Token);
                        _proxyCts = null;
                        if (made == null && !copy.IsCancellationRequested) Prepared.Failed(item.Id);
                    }
                    // Ready to be watched: counted now. Its people come too while it is here, so it does not come a second time for them.
                    PrepareProblem = "";
                    Report(new IndexerStatus(IndexerPhase.Analysis, "Preparing folders for watching", ++done, total, false, WorkStage.Prepare));
                    if (item.IsVideo && _people != null && !IsPaused(WorkStage.People) && _repo.PeopleVersionOf(item.Id) < PeopleVersion &&
                        !(SharedAs?.Invoke() is { } me && _repo.PeopleFromAnother(item.Id, PeopleVersion, me)))
                    {
                        Report(new IndexerStatus(IndexerPhase.Analysis, $"Preparing folders for watching: {item.RelPath} is ready, now its people while it is here",
                            done, total, false, WorkStage.Prepare));
                        await LookForPeopleAsync(item, ct);
                    }
                    continue;
                }
                catch (Cloud.NoRoomException e)
                {
                    // Tried again in a few minutes: space may be freed meanwhile.
                    PrepareProblem = e.Message;
                    _prepareAgainAt = DateTime.UtcNow.AddMinutes(5);
                    return true;
                }
                catch (Exception e) when (e is Cloud.RcloneException or IOException)
                {
                    Prepared.Failed(item.Id);
                }
                Report(new IndexerStatus(IndexerPhase.Analysis, "Preparing folders for watching", ++done, total, false, WorkStage.Prepare));
            }
        }
        finally
        {
            ahead.Cancel();
            await Task.WhenAll(fetched);
        }
        LibraryChanged?.Invoke();
        return true;
    }

    /// <summary>Folders were prepared or released: the work on them starts (or stops) now.</summary>
    public void PreparedChanged()
    {
        _prepareAgainAt = default;
        _wake.Release();
    }

    /// <summary>The app makes light playing copies of 360 videos when everything else is done (not the command line).</summary>
    public bool Proxies360 { get; set; }

    private readonly HashSet<long> _proxyFailed = [];
    private CancellationTokenSource? _proxyCts;
    private CancellationTokenSource? _scanCts;

    /// <summary>One 360 video without its playing copy, the newest first, while the copies have room.</summary>
    private async Task<bool> Proxy360BatchAsync(CancellationToken ct)
    {
        if (!Proxy360.HasRoom) return false;
        var all360 = _repo.Query(new MediaFilter { Kind = MediaKind.Video })
            .Where(v => Fisheye360.IsDualFisheye(v.RelPath) && Cloud.MediaFiles.IsLocal(v)).ToList();
        var videos = all360.Where(v => !_proxyFailed.Contains(v.Id) && Proxy360.Ready(v) == null).ToList();
        if (videos.Count == 0) return false;
        Report(new IndexerStatus(IndexerPhase.Analysis, "Preparing 360 videos for smooth playing", all360.Count - videos.Count, all360.Count, false, WorkStage.Videos360));
        using var cts = _proxyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var made = await Proxy360.GetAsync(videos[0], cts.Token);
        _proxyCts = null;
        if (cts.IsCancellationRequested) return !_paused && !IsPaused(WorkStage.Videos360);
        if (made == null) _proxyFailed.Add(videos[0].Id);
        return true;
    }

    /// <summary>For the command line: does all the work in the calling task (do not combine with Start).</summary>
    public async Task RunUntilIdleAsync(bool scan, CancellationToken ct)
    {
        _scanRequested = scan;
        while (await StepAsync(ct)) { }
    }

    /// <summary>All sources, or only these.</summary>
    private async Task ScanAllAsync(long[]? only, CancellationToken ct)
    {
        using var cts = _scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await ScanSourcesAsync(only, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Paused in the middle: asked for again, and it goes on from where it was (what was read is known).
            if (only == null) _scanRequested = true;
            else lock (_scanSources) _scanSources.UnionWith(only);
        }
        finally
        {
            _scanCts = null;
            // What came without a date of its own (read before, or from another computer) is dated by its folder.
            if (_repo.DateByFolderNames() > 0) LibraryChanged?.Invoke();
            if (_events != null)
            {
                _events.Rebuild();
                _identityDirty = true;
            }
        }
    }

    private async Task ScanSourcesAsync(long[]? only, CancellationToken ct)
    {
        foreach (var source in _repo.ListSources().Where(s => s.Enabled && (only == null || only.Contains(s.Id))))
        {
            // Another computer's backup: which files it has comes from that computer (the catalog), the same as on
            // every computer, without downloading each of them to find out.
            if (MomentFinder.Sync.Catalog.KnownFromOthers(_repo.Db, source)) continue;
            // Files are being put into it or moved in it right now: it is read when that is done.
            if (Busy?.Invoke(source.Id) == true)
            {
                lock (_scanSources) _scanLater.Add(source.Id);
                continue;
            }
            ScanningSourceId = source.Id;
            var started = DateTimeOffset.UtcNow;
            Report(new IndexerStatus(IndexerPhase.Scanning, $"Looking for new photos and videos in {source.Name}", 0, 0, false, WorkStage.Reading));
            // What a long scan found so far shows while it runs (a cloud folder of thousands of photos takes a while).
            var progress = new Progress<string>(m =>
            {
                var count = System.Text.RegularExpressions.Regex.Match(m, @"(\d+)/(\d+)$");
                Report(count.Success
                    ? new IndexerStatus(IndexerPhase.Scanning, m[..count.Index].TrimEnd(' ', ':'), int.Parse(count.Groups[1].Value), int.Parse(count.Groups[2].Value), false, WorkStage.Reading)
                    : new IndexerStatus(IndexerPhase.Scanning, m, 0, 0, false, WorkStage.Reading));
                LibraryChanged?.Invoke();
            });
            try
            {
                var found = await _scanner.ScanAsync(source, progress, ct);
                _scanFailed.TryRemove(source.Id, out _);
                LogRead(source, found, started);
                // A folder that lives in the cloud: the other computers learn what was found in it.
                if (source.Kind == SourceKinds.Cloud) MomentFinder.Sync.Catalog.Publish(_repo.Db, source.Id);
            }
            catch (DirectoryNotFoundException)
            {
                // Disconnected disk: its items stay, just are not updated.
            }
            catch (Exception e) when (e is Cloud.RcloneException or IOException)
            {
                // One folder the cloud did not answer for: the others are read anyway, this one at the next scan.
                var why = e.Message.Split('\n')[0].Trim();
                // Said in the history when it starts (or the reason changes), not at every hourly try.
                if (ScanFailure(source.Id) != why)
                    _log?.Add(WorkStage.Reading, $"{source.Name} could not be read ({why})", started, DateTimeOffset.UtcNow - started, problem: true);
                _scanFailed[source.Id] = why;
                Report(new IndexerStatus(IndexerPhase.Scanning, $"{source.Name} could not be read now ({e.Message}); it is tried again later", 0, 0, false, WorkStage.Reading));
            }
            finally
            {
                ScanningSourceId = null;
            }
            LibraryChanged?.Invoke();
        }
    }

    /// <summary>A folder was read: in the history when something was found, or when it took a while (the hourly look that finds nothing is not).</summary>
    private void LogRead(Source source, ScanResult found, DateTimeOffset started)
    {
        var took = DateTimeOffset.UtcNow - started;
        if (_log == null || found.Added + found.Changed + found.Missing + found.Moved == 0 && took < TimeSpan.FromMinutes(1)) return;
        var parts = new List<string>();
        if (found.Added > 0) parts.Add($"{found.Added:N0} new");
        if (found.Changed > 0) parts.Add($"{found.Changed:N0} changed");
        if (found.Moved > 0) parts.Add($"{found.Moved:N0} moved");
        if (found.Missing > 0) parts.Add($"{found.Missing:N0} gone");
        _log.Add(WorkStage.Reading, $"Read {source.Name}: " + (parts.Count == 0 ? "nothing new" : string.Join(", ", parts)), started, took, found.Added);
    }

    /// <summary>Files known elsewhere in the library get their twin's thumbnail and analysis, without reading them.</summary>
    private bool TwinBatch()
    {
        var done = _twins.CopyBatch(_sceneIndex, 200);
        if (done == 0) return false;
        Report(new IndexerStatus(IndexerPhase.Thumbnails, $"Copies of files it knows already: {done}", 0, 0, false, WorkStage.Thumbnails));
        LibraryChanged?.Invoke();
        return true;
    }

    private async Task<bool> ThumbnailBatchAsync(CancellationToken ct)
    {
        var batch = _repo.PendingThumbs(64);
        if (batch.Count == 0) return false;
        var stats = _repo.Stats(AnalysisVersion);
        var done = (int)stats.Thumbnailed;
        await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2), CancellationToken = ct },
            async (item, token) =>
            {
                await EnsureThumbnailAsync(item, token, regenerate: true);
                var n = Interlocked.Increment(ref done);
                Report(new IndexerStatus(IndexerPhase.Thumbnails, "Making thumbnails", n, (int)stats.Total, false, WorkStage.Thumbnails));
            });
        LibraryChanged?.Invoke();
        return true;
    }

    private readonly SemaphoreSlim _thumbGate = new(Math.Max(2, Environment.ProcessorCount / 2));

    /// <summary>The address a video of a cloud folder can be read from in parts (null: it cannot); set by the host.</summary>
    public Func<MediaItem, CancellationToken, Task<string?>>? VideoStream { get; set; }

    /// <summary>Also called by the grid for an item it shows before the indexer got to it.</summary>
    public async Task<string?> EnsureThumbnailAsync(MediaItem item, CancellationToken ct, bool regenerate = false)
    {
        var path = _paths.ThumbPath(item.Id);
        if (!regenerate && File.Exists(path)) return path;
        await _thumbGate.WaitAsync(ct);
        try
        {
            if (!regenerate && File.Exists(path)) return path;
            bool ok;
            try
            {
                // A video that is only in the cloud: one frame is read from where it is, the video is not downloaded
                // for a thumbnail.
                var stream = item.IsVideo && VideoStream != null && !Fisheye360.IsDualFisheye(item.FullPath) && Cloud.MediaFiles.LocalNow(item) == null
                    ? await VideoStream(item, ct)
                    : null;
                // Otherwise where the file is on this computer: a cloud item's fetched copy, or the file it was uploaded from.
                ok = stream != null && await ImageCodec.CreateThumbnailAsync(item, stream, path, ct) ||
                     await ImageCodec.CreateThumbnailAsync(item, await Cloud.MediaFiles.LocalPathAsync(item, ct), path, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException and not Cloud.NoRoomException)
            {
                ok = false;
            }
            _repo.SetThumbState(item.Id, ok ? ThumbStates.Ready : ThumbStates.Failed);
            return ok ? path : null;
        }
        finally
        {
            _thumbGate.Release();
        }
    }

    private async Task<bool> AnalysisBatchAsync(CancellationToken ct)
    {
        if (_sceneModel is not { } model || _sceneIndex is not { } index) return false;
        var batch = _repo.PendingAnalysis(AnalysisVersion, 16);
        if (batch.Count == 0) return false;
        var stats = _repo.Stats(AnalysisVersion);
        var done = (int)stats.Analyzed;
        // Cloud videos (and 360 photos) are read whole: the next ones come while the model looks at this one. One
        // after another, the line stood still during each analysis and the model waited for each download.
        using var ahead = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fetched = FetchAhead(batch, i => i.IsVideo || Fisheye360.IsDualFisheye(i.FullPath), ahead.Token);
        try
        {
            // Each item waits for its own download, not in the queue of the ones coming after it.
            var arrived = batch.Zip(fetched).ToDictionary(p => p.First.Id, p => p.Second);
            await AnalyzeBatchAsync(batch, arrived, model, index, stats, done, ct);
        }
        finally
        {
            // Paused or stopped: what was not needed yet stops coming.
            ahead.Cancel();
            await Task.WhenAll(fetched);
        }
        return true;
    }

    private async Task AnalyzeBatchAsync(List<MediaItem> batch, Dictionary<long, Task> arrived, ISceneModel model, IVectorIndex index, LibraryStats stats, int done,
        CancellationToken ct)
    {
        // 360 photos: views all around, like the frames of a 360 video.
        foreach (var photo in batch.Where(i => !i.IsVideo && Fisheye360.IsDualFisheye(i.FullPath)))
        {
            await arrived[photo.Id];
            var local = await Cloud.MediaFiles.LocalPathAsync(photo, ct);
            var (lens0, lens1) = await BackgroundWork.Run(() => Fisheye360.SplitSideBySide(RgbImage.Load(local, 2048)), ct);
            await Embed360Async(photo, local, [(0, lens0, lens1)], model, index, ct);
            _repo.SetAnalysisVersion(photo.Id, AnalysisVersion);
            Report(new IndexerStatus(IndexerPhase.Analysis, "Learning what is in the pictures, for the search", ++done, (int)stats.Total, false, WorkStage.Search));
        }
        var photos = batch.Where(i => !i.IsVideo && !Fisheye360.IsDualFisheye(i.FullPath)).ToList();
        if (photos.Count > 0)
        {
            var vectors = await BackgroundWork.Run(() => model.EmbedImages(photos.Select(p => _paths.ThumbPath(p.Id)).ToList()), ct);
            for (var i = 0; i < photos.Count; i++)
            {
                index.Put(photos[i].Id, [new VectorRow(photos[i].Id, 0, vectors[i])]);
                _repo.SetAnalysisVersion(photos[i].Id, AnalysisVersion);
            }
            done += photos.Count;
            Report(new IndexerStatus(IndexerPhase.Analysis, "Learning what is in the pictures, for the search", done, (int)stats.Total, false, WorkStage.Search));
        }

        foreach (var video in batch.Where(i => i.IsVideo))
        {
            if (_paused || IsPaused(WorkStage.Search)) break;
            Report(new IndexerStatus(IndexerPhase.Analysis, "Learning what is in the pictures, for the search, now " + TheVideo(video),
                done, (int)stats.Total, false, WorkStage.Search));
            await arrived[video.Id];
            await AnalyzeVideoAsync(video, model, index, ct);
            _repo.SetAnalysisVersion(video.Id, AnalysisVersion);
            Report(new IndexerStatus(IndexerPhase.Analysis, "Learning what is in the pictures, for the search", ++done, (int)stats.Total, false, WorkStage.Search));
            // A video from the cloud is on this computer now: its people are looked for at once. Later the cache had
            // let it go and it came a second time (558 GB of camcorder videos were about 1.1 TB of downloads).
            if (video.Remote != null && _people != null && !IsPaused(WorkStage.People) && Cloud.MediaFiles.LocalNow(video) != null &&
                _repo.PeopleVersionOf(video.Id) < PeopleVersion)
            {
                // Part of this step (it says how far this step is), not the people step: that one waits for its turn.
                Report(new IndexerStatus(IndexerPhase.People, "Learning what is in the pictures, for the search, and the people of this video from the cloud while it is here",
                    done, (int)stats.Total, false, WorkStage.Search));
                await LookForPeopleAsync(video, ct);
            }
        }
    }

    /// <summary>
    /// "the video 2026/Trip/VID_1.insv (1.2 GB), coming from the cloud": which video and whether it is still coming.
    /// A cloud video (or a 360 one) takes minutes, and the count stands still meanwhile.
    /// </summary>
    private static string TheVideo(MediaItem video)
    {
        var coming = video.Remote != null && Cloud.MediaFiles.LocalNow(video) == null ? ", coming from the cloud" : "";
        return $"the video {video.RelPath} ({Cloud.Rclone.SizeText(video.Size)}){coming}";
    }

    /// <summary>
    /// The people of an item were looked for just now (again, when the user turned it): what was shown of them
    /// before is replaced. Raised on a background thread.
    /// </summary>
    public event Action<long>? PeopleFound;

    private async Task<bool> PeopleBatchAsync(CancellationToken ct)
    {
        if (_people == null) return false;
        var batch = _repo.PendingPeople(PeopleVersion, 24, SharedAs?.Invoke());
        if (batch.Count == 0) return false;
        PeopleClaim?.Invoke(batch, true);
        var looked = 0;
        var stats = _repo.Stats(AnalysisVersion);
        var done = (int)stats.PeopleAnalyzed;
        // The cloud files of the batch come a few at once while the model looks at the ones before. One after another,
        // a photo took seconds over its single connection and the model waited for each. A copy of a file that has its
        // people already, or that comes earlier in the batch, gets them from it and does not come at all (a camera's
        // folder kept twice in the cloud were 80 GB of videos downloaded and looked at a second time).
        using var ahead = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var seen = new HashSet<(string?, long)>();
        var copies = batch.Where(i => !seen.Add((i.QuickHash, i.Size)) && i.QuickHash != null || _twins.HasPeopleTwin(i.Id, PeopleVersion))
            .Select(i => i.Id).ToHashSet();
        var fetched = FetchAhead(batch, i => !copies.Contains(i.Id), ahead.Token);
        try
        {
            for (var i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                if (_paused || IsPaused(WorkStage.People)) break;
                if (item.IsVideo)
                    Report(new IndexerStatus(IndexerPhase.People, "Looking for people in the pictures, now " + TheVideo(item), done, (int)stats.Total, false, WorkStage.People));
                await fetched[i];
                await LookForPeopleAsync(item, ct);
                looked++;
                Report(new IndexerStatus(IndexerPhase.People, "Looking for people in the pictures", ++done, (int)stats.Total, false, WorkStage.People));
            }
        }
        finally
        {
            // Paused or stopped: what was not needed yet stops coming.
            ahead.Cancel();
            // Another computer may look at the rest.
            if (looked < batch.Count) PeopleClaim?.Invoke(batch.Skip(looked).ToList(), false);
            await Task.WhenAll(fetched);
        }
        _identityDirty = true;
        if (_sinceIdentity >= 300 && _identity != null && !IsPaused(WorkStage.Matching))
        {
            _sinceIdentity = 0;
            _identityDirty = false;
            _identityWanted = false;
            await MatchPeopleAsync(ct);
        }
        return true;
    }

    private async Task LookForPeopleAsync(MediaItem item, CancellationToken ct)
    {
        var failed = false;
        try
        {
            // The same file elsewhere in the library was looked at already: its people are this one's.
            if (!_twins.CopyPeople(item.Id, PeopleVersion)) await _people!.AnalyzeAsync(item, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException and not Cloud.NoRoomException)
        {
            // Unreadable file: it stays without people, the rest goes on. A full disk stops the batch instead:
            // the files are fine, they are looked at once there is room.
            failed = true;
        }
        _repo.SetPeopleVersion(item.Id, PeopleVersion, failed);
        PeopleFound?.Invoke(item.Id);
        // Match from time to time, so names spread while a large library is still being analyzed.
        if (++_sinceIdentity >= 300) _identityDirty = true;
    }

    /// <summary>The whole library matched to the people the user named, with every step of it said (a big library takes a while).</summary>
    private async Task MatchPeopleAsync(CancellationToken ct)
    {
        void Say(string step) => Report(new IndexerStatus(IndexerPhase.People, "Who is who: " + char.ToLowerInvariant(step[0]) + step[1..], 0, 0, false, WorkStage.Matching));
        await BackgroundWork.Run(() => _identity!.Recompute(Say), ct);
        _lastIdentity = DateTime.UtcNow;
    }

    /// <summary>
    /// The cloud files of a batch that the analysis reads whole, started coming (MediaFiles lets a few come at once):
    /// one task per item of the batch, done at once for those that need nothing.
    /// </summary>
    private static List<Task> FetchAhead(List<MediaItem> batch, Func<MediaItem, bool> needsFile, CancellationToken ct, bool hurry = false)
    {
        // Not more than 5 GB ahead: 24 videos of a 360 camera are 100 GB, and a small cache would throw the first
        // ones out again before they were looked at.
        const long room = 5L << 30;
        long coming = 0;
        return batch.Select(item => item.Remote == null || !needsFile(item) || (coming += item.Size) > room
            ? Task.CompletedTask
            : FetchAheadAsync(item, ct, hurry)).ToList();
    }

    /// <summary>
    /// A cloud file brought to this computer before its analysis needs it (MediaFiles lets a few come at once). Never
    /// fails: a file that does not come is met again by the analysis, which then leaves it without people.
    /// </summary>
    private static async Task FetchAheadAsync(MediaItem item, CancellationToken ct, bool hurry)
    {
        if (Cloud.MediaFiles.LocalNow(item) != null) return;
        try
        {
            await Cloud.MediaFiles.LocalPathAsync(item, ct, hurry: hurry);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>A 360 item for the search: four views around at every moment, each one a row (the best one counts).</summary>
    private async Task Embed360Async(MediaItem item, string local, List<(int TimeMs, RgbImage Lens0, RgbImage Lens1)> moments, ISceneModel model,
        IVectorIndex index, CancellationToken ct)
    {
        var dir = Path.Combine(_paths.CacheDir, "views", item.Id.ToString());
        Directory.CreateDirectory(dir);
        try
        {
            var files = new List<(int TimeMs, string Path)>();
            foreach (var (time, lens0, lens1) in moments)
                foreach (var (yaw, view) in await BackgroundWork.Run(() => Fisheye360.ViewsAround(lens0, lens1, 4, 320, 320, 100, Fisheye360.ModelOf(local),
                             item.IsVideo ? Fisheye360.LevelAt(local, time / 1000.0) : null).ToList(), ct))
                {
                    var file = Path.Combine(dir, $"{time}_{(int)yaw}.jpg");
                    view.SaveJpeg(file, 85);
                    files.Add((time, file));
                }
            var rows = new List<VectorRow>();
            foreach (var chunk in files.Chunk(8))
            {
                var vectors = await BackgroundWork.Run(() => model.EmbedImages(chunk.Select(c => c.Path).ToList()), ct);
                for (var i = 0; i < chunk.Length; i++) rows.Add(new VectorRow(item.Id, chunk[i].TimeMs, vectors[i]));
            }
            if (rows.Count > 0) index.Put(item.Id, rows);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private async Task AnalyzeVideoAsync(MediaItem video, ISceneModel model, IVectorIndex index, CancellationToken ct)
    {
        var duration = (video.DurationMs ?? 0) / 1000.0;
        // About 40 frames per video, at least every 30 s, at most every 2 s.
        var interval = Math.Clamp(duration / 40, 2, 30);
        var dir = Path.Combine(_paths.CacheDir, "frames", video.Id.ToString());
        if (Fisheye360.IsDualFisheye(video.FullPath))
        {
            try
            {
                var local = await Cloud.MediaFiles.LocalPathAsync(video, ct);
                var dual = duration > 0 ? await FFmpeg.ExtractDualFramesAsync(local, interval, 60, dir, 512, ct) : [];
                var moments = new List<(int, RgbImage, RgbImage)>();
                foreach (var f in dual)
                    moments.Add(await BackgroundWork.Run(() => (f.TimeMs, RgbImage.Load(f.Lens0, 512), RgbImage.Load(f.Lens1, 512)), ct));
                await Embed360Async(video, local, moments, model, index, ct);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return;
        }
        try
        {
            var frames = duration > 0
                ? await FFmpeg.ExtractFramesAsync(await Cloud.MediaFiles.LocalPathAsync(video, ct), interval, 60, dir, 256, ct)
                : [];
            if (frames.Length == 0)
            {
                // Unknown length or no keyframes found: the thumbnail stands for the video.
                var thumb = _paths.ThumbPath(video.Id);
                if (File.Exists(thumb))
                    index.Put(video.Id, [new VectorRow(video.Id, 0, (await BackgroundWork.Run(() => model.EmbedImages([thumb]), ct))[0])]);
                return;
            }
            var rows = new List<VectorRow>();
            foreach (var chunk in frames.Chunk(8))
            {
                var vectors = await BackgroundWork.Run(() => model.EmbedImages(chunk), ct);
                for (var i = 0; i < chunk.Length; i++)
                {
                    var n = int.Parse(Path.GetFileNameWithoutExtension(chunk[i])) - 1;
                    rows.Add(new VectorRow(video.Id, (int)(n * interval * 1000), vectors[i]));
                }
            }
            index.Put(video.Id, rows);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _stop.Dispose();
    }
}
