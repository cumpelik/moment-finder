using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MomentFinder.Analysis;
using MomentFinder.App.Services;
using Material.Icons;
using MomentFinder.Buckets;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Memories;
using MomentFinder.People;
using MomentFinder.Search;

namespace MomentFinder.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly LibraryHost _host;
    private readonly DispatcherTimer _searchDebounce;
    private readonly DispatcherTimer _refreshThrottle;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _downloadCts;
    private int _anchorIndex = -1;
    private bool _refreshPending;
    private bool _starting = true;

    public ThumbnailLoader Thumbnails { get; }
    /// <summary>Videos of the cloud folders, played while they come.</summary>
    public Cloud.CloudStreams Streams => _host.Cloud.Streams;
    public PeopleViewModel People { get; }

    /// <summary>What the main area shows: the grid of photos, or one of the people screens.</summary>
    public bool IsGridMode => CurrentScope?.Kind is not (SidebarKind.Groups or SidebarKind.Review or SidebarKind.Activity or SidebarKind.Memories) && !ShowPersonFaces;
    /// <summary>Memories: who, where and when on top, what that gives below, as a page in place of the photos.</summary>
    public bool IsMemoriesMode => CurrentScope?.Kind == SidebarKind.Memories;
    public MemoriesViewModel Memories { get; }
    /// <summary>The movies being made of the shots of Memories.</summary>
    public MovieJobsViewModel Movies { get; }
    /// <summary>Copies being saved to this computer (Download, a bucket copied out).</summary>
    public DownloadsViewModel Downloads { get; } = new();
    /// <summary>The views of 360 videos that follow people: made once for the show and the movies.</summary>
    public Views360 Views360 => _host.Views360;
    /// <summary>What is going on in the background, as a page in place of the photos.</summary>
    public bool IsActivityMode => CurrentScope?.Kind == SidebarKind.Activity;
    /// <summary>The page shows photos (or a person's faces) and says how many: not Who is this, the review, What is going on.</summary>
    public bool ShowsResults => !IsPeopleScreen && !IsActivityMode && !IsMemoriesMode;
    public SidebarEntry? ActivityEntry => SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Activity);
    public bool IsGroupsMode => CurrentScope?.Kind == SidebarKind.Groups;
    public bool IsReviewMode => CurrentScope?.Kind == SidebarKind.Review;
    public bool IsPersonScope => CurrentScope?.Kind == SidebarKind.Person;
    public bool IsPeopleScreen => IsGroupsMode || IsReviewMode;

    /// <summary>In a person's scope: the faces and figures instead of the photos.</summary>
    [ObservableProperty] private bool _showPersonFaces;

    /// <summary>The left panel from the top: the library, the sources, the buckets and what there is to do about people.</summary>
    public ObservableCollection<object> SidebarItems { get; } = [];
    /// <summary>The named people, under the rest in a list that scrolls by itself: there can be hundreds of them.</summary>
    public ObservableCollection<SidebarEntry> SidebarPeople { get; } = [];
    /// <summary>The names have a line above them that parts them from Who is this and the review.</summary>
    public bool HasSidebarPeople => SidebarPeople.Count > 0;
    private IEnumerable<SidebarEntry> SidebarEntries => SidebarItems.OfType<SidebarEntry>().Concat(SidebarPeople);
    public ObservableCollection<Bucket> Buckets { get; } = [];
    public bool HasBuckets => Buckets.Count > 0;

    [ObservableProperty] private object? _selectedSidebarItem;
    [ObservableProperty] private ObservableCollection<TileViewModel> _tiles = [];
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _resultSummary = "";
    /// <summary>
    /// A search by what is in the picture found nothing, and the search does not know all the photos yet: said where
    /// the results would be (empty: not shown), so an empty window is not taken for "there is no such photo".
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SearchWaiting))] private string _searchWaitText = "";
    public bool SearchWaiting => SearchWaitText.Length > 0;
    [ObservableProperty] private Bucket? _activeBucket;
    [ObservableProperty] private double _tileSize = 180;

    [ObservableProperty] private string _indexerText = "";
    [ObservableProperty] private double _indexerProgress;
    [ObservableProperty] private bool _indexerBusy;
    /// <summary>False while the work has no count to show (matching people, reading a folder): the bar moves anyway.</summary>
    [ObservableProperty] private bool _indexerProgressKnown;
    [ObservableProperty] private bool _indexerPaused;

    [ObservableProperty] private string _modelText = "";
    [ObservableProperty] private bool _canDownloadModel;
    [ObservableProperty] private bool _isDownloadingModel;
    [ObservableProperty] private double _downloadProgress;
    /// <summary>The invitation to download the models, shown above the results until they are installed.</summary>
    [ObservableProperty] private string _aiSetupText = "";
    [ObservableProperty] private string _aiSetupTitle = "";
    /// <summary>Progress or the outcome of the model download, in the banner.</summary>
    [ObservableProperty] private string _downloadText = "";

    [ObservableProperty] private string _mirrorText = "";
    [ObservableProperty] private int _slideSeconds = 5;
    /// <summary>Videos play only the moments of the searched person or the matching part.</summary>
    [ObservableProperty] private bool _videoHighlightsOnly;

    /// <summary>The view opens the player window.</summary>
    /// <summary>InWindow: full screen; otherwise the panel under the thumbnails.</summary>
    public event Action<PlayerViewModel, bool>? PlayerRequested;
    /// <summary>A new search or scope (not a refresh of the same one): the view scrolls to the top.</summary>
    public event Action? ResultsReset;

    public MainViewModel(LibraryHost host)
    {
        _host = host;
        host.Indexer.Proxies360 = true;
        Thumbnails = new ThumbnailLoader(host.Indexer, host.Paths, host.Cloud.Streams);
        People = new PeopleViewModel(host, Thumbnails, () => Dispatcher.UIThread.Post(RebuildSidebar));
        Movies = new MovieJobsViewModel(host.Movies);
        Memories = new MemoriesViewModel(host, Thumbnails, Movies);
        Memories.PlayRequested += shots => MemoriesPlayerRequested?.Invoke(
            new MemoriesPlayerViewModel(shots, this, Memories.HasMusic ? Memories.MusicFolder : null, Memories.PlayMusic, Memories.MusicBalance), shots);
        host.Identity.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            RebuildSidebar();
            if (IsPersonScope && !ShowPersonFaces) _ = RunSearchAsync(keepSelection: true);
            if (IsPersonScope && ShowPersonFaces && CurrentScope is { } p) People.LoadPerson(p.Id);
            if (IsGroupsMode) People.LoadClusters();
            // The matching changed the guesses: the questions after the one on screen follow.
            if (IsReviewMode) People.RefreshReview();
        });
        _searchDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) =>
        {
            _searchDebounce!.Stop();
            _ = RunSearchAsync(keepSelection: false);
        });
        _refreshThrottle = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) =>
        {
            _refreshThrottle!.Stop();
            // The next wait: a few seconds, longer the longer the search takes (at most a minute and a half).
            _refreshThrottle.Interval = TimeSpan.FromSeconds(Math.Clamp(_lastSearch.TotalSeconds * 8, 3, 90));
            if (!_refreshPending) return;
            _refreshPending = false;
            RefreshSidebarCounts();
            // A text search is not repeated by itself: its results would jump around while the user looks at them.
            // Unless it found nothing yet (nothing to jump), or the search knows many more photos than when it ran:
            // a library this computer just joined fills in within minutes, and its first few results are not all.
            var knows = _counts?.Stats.Analyzed ?? 0;
            if (string.IsNullOrWhiteSpace(QueryParser.Parse(SearchText, _host.Search.People).Text) || Tiles.Count == 0 ||
                knows - _searchKnew > Math.Max(500, _searchKnew / 5))
                _ = RunSearchAsync(keepSelection: true);
        });

        if (int.TryParse(host.Db.GetSetting("slide_seconds"), CultureInfo.InvariantCulture, out var s)) _slideSeconds = s;
        // Videos found by a person or a description start on those moments unless the user chose whole videos.
        _videoHighlightsOnly = host.Db.GetSetting("video_highlights") != "0";
        _previewMode = host.Db.GetSetting("open_in") switch
        {
            "below" => PreviewMode.Below,
            "right" => PreviewMode.Right,
            "window" => PreviewMode.Window,
            // Saved by an older version, before the choice of where.
            _ => host.Db.GetSetting("open_in_panel") == "1" ? PreviewMode.Below : PreviewMode.Window,
        };
        _sidebarVisible = host.Db.GetSetting("sidebar_hidden") != "1";
        LoadBrowseSettings();
        LoadOpenFolders();

        LibraryCopy = new LibraryCopyViewModel(host);
        CloudJobs = new CloudJobsViewModel(host.Jobs);
        Activity = new ActivityViewModel(host, CloudJobs, Movies);
        // Uploaded, moved or deleted in the cloud: the photos shown follow.
        host.Jobs.LibraryChanged += () => Dispatcher.UIThread.Post(() =>
        {
            _refreshPending = true;
            if (!_refreshThrottle!.IsEnabled) _refreshThrottle.Start();
        });
        // Only the latest, and after the user's clicks and keys: the analysis reports with every photo, many times a
        // second, and every report went through the window's thread ahead of them.
        host.Indexer.StatusChanged += st =>
        {
            _indexerStatus = st;
            if (Interlocked.Exchange(ref _indexerStatusPosted, 1) == 1) return;
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _indexerStatusPosted, 0);
                if (_indexerStatus is { } latest) OnIndexerStatus(latest);
            }, DispatcherPriority.Background);
        };
        Activity.IndexerTextChanged += text => IndexerText = text;
        host.Mirrors.StatusChanged += text => Dispatcher.UIThread.Post(() => MirrorText = text.Length > 0 ? text : CloudSummary());
        host.Mirrors.MirrorsChanged += () => Dispatcher.UIThread.Post(OnCloudChanged);
        host.Mirrors.FoldersChanged += host.Indexer.RequestScan;
        // Another computer of the library changed something: names, buckets and who is who show it, its folders are read.
        host.Sync.FoldersChanged += () => Dispatcher.UIThread.Post(() =>
        {
            RebuildSidebar();
            host.Indexer.RequestScan();
        });
        host.Sync.FoldersArrived += () => Dispatcher.UIThread.Post(RebuildSidebar);
        host.Sync.StatusChanged += text => Dispatcher.UIThread.Post(() => MirrorText = text.Length > 0 ? text : CloudSummary());
        host.Sync.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            host.RefreshNames();
            host.Indexer.RequestIdentity();
            RebuildSidebar();
            _refreshPending = true;
            if (!_refreshThrottle!.IsEnabled) _refreshThrottle.Start();
        });
        host.Mirrors.Copying += (id, p) => Dispatcher.UIThread.Post(() => OnCopying(id, p));
        host.Indexer.LibraryChanged += () => Dispatcher.UIThread.Post(() =>
        {
            _refreshPending = true;
            if (!_refreshThrottle.IsEnabled) _refreshThrottle.Start();
        });
    }

    public void Start()
    {
        RebuildSidebar();
        SelectedSidebarItem = SidebarItems.OfType<SidebarEntry>().First();
        if (long.TryParse(_host.Db.GetSetting("active_bucket"), out var activeId))
            ActiveBucket = Buckets.FirstOrDefault(b => b.Id == activeId);
        _starting = false;
        _ = RunSearchAsync(keepSelection: false);
        _host.Indexer.Start(scanNow: true);
        _host.Mirrors.Start();
        _host.Jobs.Start();
        _host.Movies.Start();
        _host.Sync.Start();
        _ = LibraryCopy.KeepFamilyLibraryAsync();
        // A folder that changed is read again, and its backup follows, once it has been quiet for a while.
        _watcher = new FolderWatcher(_host.Repo);
        _watcher.FolderChanged += id =>
        {
            _host.Indexer.RequestScan(id);
            _host.Mirrors.FolderChanged(id);
        };
        _ = LoadModelAsync();
    }

    // ---- sidebar ----

    /// <summary>
    /// The counts that take a while in a big library (groups of unnamed faces and figures, suggestions, best moments):
    /// worked out in the background, the sidebar shows the last ones and is built again when they change.
    /// </summary>
    private sealed record SidebarCounts(int Groups, long Suggestions, int Best, LibraryStats Stats, Dictionary<long, long> BySource,
        List<Person> Persons, List<FolderCount> Folders, List<PendingFolder> Pending, bool HasSearch, bool HasPeople, List<PreparedState> Prepared)
    {
        /// <summary>
        /// Groups, Suggestions and Best are known. They come seconds after the rest (on the real library 8 s at the
        /// start against a quarter of a second): the folders do not wait for them.
        /// </summary>
        public bool PeopleKnown { get; init; }

        /// <summary>
        /// The folders of this computer that are not there now (a disk that is not connected). Looked at with the
        /// counts, off the window's thread: a disk that sleeps or a network folder that does not answer takes seconds.
        /// </summary>
        public HashSet<long> Away { get; init; } = [];

        // Equal when the sidebar would look the same (the dictionaries and lists compared by content).
        public bool Same(SidebarCounts? other) => other != null && PeopleKnown == other.PeopleKnown && Groups == other.Groups && Suggestions == other.Suggestions &&
            Best == other.Best && Stats.Total == other.Stats.Total && Stats.Photos == other.Stats.Photos &&
            Stats.Videos == other.Stats.Videos && Stats.Analyzed == other.Stats.Analyzed && BySource.Count == other.BySource.Count &&
            BySource.All(kv => other.BySource.GetValueOrDefault(kv.Key, -1) == kv.Value) &&
            Persons.Select(p => (p.Id, p.Name, p.MediaCount)).SequenceEqual(other.Persons.Select(p => (p.Id, p.Name, p.MediaCount))) &&
            Folders.Select(f => (f.SourceId, f.Folder, f.Count)).SequenceEqual(other.Folders.Select(f => (f.SourceId, f.Folder, f.Count))) &&
            HasSearch == other.HasSearch && HasPeople == other.HasPeople && Prepared.SequenceEqual(other.Prepared) && Away.SetEquals(other.Away) &&
            Pending.Select(f => (f.SourceId, f.Folder, f.Listed, f.Thumbnails, f.Search, f.People))
                .SequenceEqual(other.Pending.Select(f => (f.SourceId, f.Folder, f.Listed, f.Thumbnails, f.Search, f.People)));
    }

    private volatile IndexerStatus? _indexerStatus;
    private int _indexerStatusPosted;

    private SidebarCounts? _counts;
    private int _countsRunning;
    private bool _countsAgain;

    private void RefreshCounts()
    {
        if (Interlocked.Exchange(ref _countsRunning, 1) == 1)
        {
            _countsAgain = true;
            return;
        }
        _ = Task.Run(() =>
        {
            SidebarCounts? counts = null;
            try
            {
                var library = new SidebarCounts(0, 0, 0,
                    _host.Repo.Stats(Indexer.AnalysisVersion),
                    _host.Repo.CountBySource(),
                    _host.People.ListPersons(),
                    _host.Repo.FolderCounts().OrderBy(f => f.SourceId).ThenBy(f => f.Folder, StringComparer.Ordinal).ToList(),
                    // What the analysis still has to do in each folder: its mark on the left.
                    _host.Repo.PendingFolders(Indexer.AnalysisVersion).OrderBy(f => f.SourceId).ThenBy(f => f.Folder, StringComparer.Ordinal).ToList(),
                    _host.Indexer.HasSearch, _host.Indexer.HasPeople,
                    // How far the folders prepared for watching are: their marks on the left.
                    _host.Prepared.States())
                {
                    Away = _host.Repo.ListSources().Where(s => s.Kind == SourceKinds.Local && !Directory.Exists(s.Root)).Select(s => s.Id).ToHashSet(),
                };
                // The folders and their counts at once; the people's counts known before stay meanwhile.
                Dispatcher.UIThread.Post(() =>
                {
                    var shown = _counts is { PeopleKnown: true } known
                        ? library with { Groups = known.Groups, Suggestions = known.Suggestions, Best = known.Best, PeopleKnown = true }
                        : library;
                    if (shown.Same(_counts)) return;
                    _counts = shown;
                    BuildSidebar();
                });
                var clusters = _host.People.UnnamedClusters();
                counts = library with
                {
                    // What Who is this shows: people seen only once are behind its checkbox, so they do not count.
                    Groups = clusters.Count + _host.People.UnnamedFigures(clusters.Select(c => c.Cluster).ToHashSet()).Count(f => f.Tracks > 1),
                    Suggestions = _host.People.SuggestionCount(),
                    Best = InterestingMoments.Find(_host.Db).Count,
                    PeopleKnown = true,
                };
            }
            catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // Tried again at the next change.
            }
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _countsRunning, 0);
                if (counts != null && !counts.Same(_counts))
                {
                    _counts = counts;
                    BuildSidebar();
                }
                if (_countsAgain)
                {
                    _countsAgain = false;
                    RefreshCounts();
                }
            });
        });
    }

    /// <summary>The sidebar as the library is now; the slow counts follow in the background.</summary>
    private void RebuildSidebar()
    {
        BuildSidebar();
        RefreshCounts();
    }

    private void BuildSidebar()
    {
        // A folder added, removed or located elsewhere is watched from now on (off this thread: a network folder may be slow).
        if (_watcher is { } watcher) _ = Task.Run(watcher.Refresh);
        // Clearing the lists makes the bound controls push null into the selections; restore them afterwards.
        _rebuilding = true;
        var selected = _scope;
        var activeId = ActiveBucket?.Id;
        // The lists are made anew: what is selected is said again at the end, also when it is the same entry.
        SelectedSidebarItem = null;
        SidebarItems.Clear();
        SidebarPeople.Clear();
        var stats = _counts?.Stats;
        var counting = _counts == null;
        SidebarItems.Add(new SidebarEntry(SidebarKind.All, 0, "All photos and videos", stats?.Total.ToString("N0") ?? "",
            stats == null ? "" : $"{stats.Photos:N0} photos, {stats.Videos:N0} videos") { Counting = counting });
        var best = _counts?.Best ?? 0;
        var peopleCounting = _counts is not { PeopleKnown: true };
        if (best > 0 || _host.PeopleModel != null)
            SidebarItems.Add(new SidebarEntry(SidebarKind.Best, 0, "Best moments", peopleCounting ? "" : best.ToString("N0"), "The best moments of your videos")
                { Counting = peopleCounting });
        SidebarItems.Add(new SidebarEntry(SidebarKind.Memories, 0, "Memories", "",
            "Say who, where and when: their photos and the best moments of their videos play one after another"));
        SidebarItems.Add(new SidebarEntry(SidebarKind.Activity, 0, "What is going on", "",
            "Everything MomentFinder does in the background: what runs now, what comes next and what was done, each with its own Pause"));
        SidebarItems.Add(new SidebarHeader("SOURCES", "Add a folder", SidebarKind.Source));
        var sources = _host.Repo.ListSources();
        _sources = sources;
        _changeable = _host.Jobs.Changeable().Select(s => s.Id).ToHashSet();
        var counts = _counts?.BySource ?? [];
        var mirrors = _host.Cloud.Mirrors().GroupBy(m => m.SourceId).ToDictionary(g => g.Key, g => g.First());
        var merges = _host.Cloud.Merges();
        foreach (var s in sources)
        {
            // A folder of a library restored from another computer, or a disk that is not connected (known with the counts).
            var away = _counts?.Away.Contains(s.Id) == true;
            var mirror = mirrors.GetValueOrDefault(s.Id);
            var entry = SourceEntry(s, away, counts.GetValueOrDefault(s.Id), mirror);
            // Its folders come with the counts: until then a bar says they are being read.
            if (_counts == null) entry = entry with { Count = "", Counting = !away && entry.HasCount };
            // A folder being added to a cloud folder: how far it is shows at the cloud folder it goes to.
            if (merges.FirstOrDefault(j => j.TargetId == s.Id) is { } incoming) entry = MergeTarget(entry, incoming);
            if (merges.FirstOrDefault(j => j.SourceId == s.Id) is { } outgoing)
                entry = entry with { CloudTip = $"Being added to {outgoing.TargetName}: see it there. Nothing here is deleted." };
            var folders = away ? null : FolderTree(s.Id, entry.CanUpload);
            var open = folders is { Children.Count: > 0 } && _openFolders.Contains((s.Id, ""));
            SidebarItems.Add(WithPrepared(WithLeft(entry, folders)) with { HasFolders = folders is { Children.Count: > 0 }, IsOpen = open });
            if (open) AddFolders(folders!, entry, 1);
            // A clone is in the library from the start, at its place among the sources, with how far its copy is.
            if (mirror != null && _host.Cloud.MoveRequested(mirror.Id)) SidebarItems.Add(CloneEntry(s, mirror));
        }
        IsLibraryEmpty = sources.Count == 0;
        SidebarItems.Add(new SidebarHeader("BUCKETS", "New bucket", SidebarKind.Bucket));
        Buckets.Clear();
        foreach (var b in _host.Buckets.List())
        {
            Buckets.Add(b);
            SidebarItems.Add(new SidebarEntry(SidebarKind.Bucket, b.Id, b.Name, b.Count.ToString("N0"), b.Name));
        }
        // The people come last: their names are a list of their own under the rest, so many of them push nothing away.
        var persons = _counts?.Persons ?? [];
        var groups = _counts?.Groups ?? 0;
        var suggestions = _counts?.Suggestions ?? 0;
        if (persons.Count > 0 || groups > 0 || suggestions > 0 || _host.PeopleModel != null)
        {
            SidebarItems.Add(new SidebarHeader("PEOPLE", "", SidebarKind.Person));
            SidebarItems.Add(new SidebarEntry(SidebarKind.Groups, 0, "Who is this?", peopleCounting ? "" : groups.ToString("N0"),
                "People nobody named yet: groups of faces, and people without a visible face (helmets, from behind)") { Counting = peopleCounting });
            SidebarItems.Add(new SidebarEntry(SidebarKind.Review, 0, "Review suggestions", peopleCounting ? "" : suggestions.ToString("N0"),
                "The analysis is not sure: confirm or reject, one key per answer") { Counting = peopleCounting });
            foreach (var p in persons)
                SidebarPeople.Add(new SidebarEntry(SidebarKind.Person, p.Id, p.Name, p.MediaCount.ToString("N0"), p.Name));
        }
        OnPropertyChanged(nameof(HasSidebarPeople));
        // A clone that is done is a source of the same id (the folder here got a new one).
        var restored = selected == null ? null : SidebarEntries.FirstOrDefault(e => e.SamePlace(selected))
            // A folder that is not there any more (moved, deleted, closed above it): its source.
            ?? (selected.IsSubfolder ? SidebarEntries.FirstOrDefault(e => e.Kind == selected.Kind && e.Id == selected.Id && !e.IsSubfolder) : null)
            ?? (selected.Kind == SidebarKind.Clone ? SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Source && e.Id == selected.Id) : null);
        ActiveBucket = activeId is { } id ? Buckets.FirstOrDefault(b => b.Id == id) : null;
        OnPropertyChanged(nameof(HasBuckets));
        _rebuilding = false;
        // The folders chosen together stay, those still on the left (one closed above them is not).
        _moreFolders = restored is { Kind: SidebarKind.Source }
            ? _moreFolders.Select(f => SidebarEntries.FirstOrDefault(e => e.SamePlace(f))).OfType<SidebarEntry>().Where(f => !f.SamePlace(restored)).ToList()
            : [];
        _choosingFolders = true;
        // A removed scope falls back to the whole library (and searches again).
        SelectedSidebarItem = restored ?? SidebarItems.OfType<SidebarEntry>().First();
        _choosingFolders = false;
        // Read-only turned on or off: what can be done in the folder shown changes with it.
        if (SelectedSidebarItem is SidebarEntry now) _scope = now;
        OnPropertyChanged(nameof(IsCloudScope));
        OnPropertyChanged(nameof(ShowUploadPanel));
        UpdateGuideButton();
    }

    // ---- a source's folders on the left ----

    /// <summary>A folder with the folders in it and how many photos and videos are in all of it.</summary>
    private sealed class FolderNode(string path)
    {
        public string Path { get; } = path;
        public long Total { get; set; }
        /// <summary>What the analysis still has to do in all of it (MediaRepository.PendingFolders).</summary>
        public long Listed { get; set; }
        public long Search { get; set; }
        public long People { get; set; }
        /// <summary>Photos and videos not gone through yet: only known from the cloud's list, or waiting for a step.</summary>
        public long Left { get; set; }
        public SortedDictionary<string, FolderNode> Children { get; } = new(StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase));
    }

    /// <summary>The folders that are open on the left (a source is its own folder ""); kept for the next start.</summary>
    private readonly HashSet<(long SourceId, string Folder)> _openFolders = [];

    /// <summary>The folders of a source from the counts, with the new empty ones made here (in the cloud, until a file goes in).</summary>
    private FolderNode? FolderTree(long sourceId, bool changeable)
    {
        var root = new FolderNode("");
        IEnumerable<(string Folder, long Count)> places = (_counts?.Folders ?? []).Where(f => f.SourceId == sourceId).Select(f => (f.Folder.TrimEnd('/'), f.Count));
        if (changeable) places = places.Concat(_newFolders.Where(f => f.SourceId == sourceId).Select(f => (f.Folder, 0L)));
        foreach (var (folder, count) in places)
        {
            root.Total += count;
            if (folder.Length == 0) continue;
            var node = root;
            var parts = folder.Split('/');
            for (var i = 0; i < parts.Length; i++)
            {
                if (!node.Children.TryGetValue(parts[i], out var child))
                    node.Children[parts[i]] = child = new FolderNode(string.Join('/', parts.Take(i + 1)));
                child.Total += count;
                node = child;
            }
        }
        var (hasSearch, hasPeople) = (_counts?.HasSearch ?? false, _counts?.HasPeople ?? false);
        foreach (var pending in (_counts?.Pending ?? []).Where(f => f.SourceId == sourceId))
        {
            // A file waits until each step is done with it: the step with the most left says how many wait.
            var left = pending.Listed + Math.Max(pending.Thumbnails, Math.Max(hasSearch ? pending.Search : 0, hasPeople ? pending.People : 0));
            FolderNode? node = root;
            foreach (var part in pending.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Prepend(""))
            {
                if (part.Length > 0 && !node.Children.TryGetValue(part, out node)) break;
                node.Listed += pending.Listed;
                node.Search += hasSearch ? pending.Search : 0;
                node.People += hasPeople ? pending.People : 0;
                node.Left += left;
            }
        }
        return root;
    }

    /// <summary>
    /// A folder the analysis has not gone through yet (people, the search) has a mark, like files on their way in a
    /// cloud drive; its tip says what waits. A folder with nothing left has none.
    /// </summary>
    private SidebarEntry WithLeft(SidebarEntry entry, FolderNode? node)
    {
        if (node == null || _counts == null) return entry;
        if (node.Left == 0)
            return _counts is { HasSearch: true, HasPeople: true } && node.Total > 0
                ? entry with { ToolTip = entry.ToolTip + "\nAll gone through: the people and the search know everything here." }
                : entry;
        var lines = new List<string> { $"Not gone through yet: {node.Left:N0} of {node.Total:N0} photos and videos here." };
        if (node.People > 0) lines.Add($"People: {node.People:N0} still to be looked through.");
        if (node.Search > 0) lines.Add($"Search: {node.Search:N0} still to be learned.");
        if (node.Listed > 0) lines.Add($"{node.Listed:N0} known only from the cloud's list, not read yet.");
        lines.Add("What is going on (on the left) says how far it is.");
        return entry with
        {
            Left = node.Left,
            LeftInCloud = node.Listed == node.Left,
            LeftTip = string.Join("\n", lines),
        };
    }

    /// <summary>A folder prepared for watching (or one in it): a mark with how far it is, like the clock of the analysis.</summary>
    private SidebarEntry WithPrepared(SidebarEntry entry)
    {
        if (!entry.IsCloud || _counts?.Prepared.FirstOrDefault(p => PreparedFolders.Inside(new FolderRef(entry.Id, entry.Folder), p.Place)) is not { } state)
            return entry;
        var tip = state.Done
            ? state.Failed > 0
                ? $"Prepared for watching: {state.Ready:N0} of {state.Total:N0} photos and videos are on this computer and play without waiting; {state.Failed:N0} could not be brought here."
                : $"Prepared for watching: all {state.Total:N0} photos and videos are on this computer and play without waiting."
            : $"Being prepared for watching: {state.Ready:N0} of {state.Total:N0} photos and videos are here, about {Cloud.Rclone.SizeText(state.BytesLeft)} still to come. What is going on (on the left) shows it.";
        return entry with
        {
            PrepareState = state.Done ? 2 : 1,
            PrepareTip = tip + "\nIt stays here until you release it (right click), or until the disk runs short of space.",
        };
    }

    /// <summary>The open folders of a source under it, each folder's own open folders under it.</summary>
    private void AddFolders(FolderNode parent, SidebarEntry source, int depth)
    {
        foreach (var (name, node) in parent.Children)
        {
            var open = node.Children.Count > 0 && _openFolders.Contains((source.Id, node.Path));
            SidebarItems.Add(WithPrepared(WithLeft(new SidebarEntry(SidebarKind.Source, source.Id, name, node.Total.ToString("N0", CultureInfo.CurrentCulture),
                $"{source.Name} / {node.Path.Replace("/", " / ")}")
            {
                IsCloud = source.IsCloud,
                Folder = node.Path,
                Depth = depth,
                HasFolders = node.Children.Count > 0,
                IsOpen = open,
                CanUpload = source.CanUpload,
                IconOverride = source.CanUpload || source.IconOverride != null ? MaterialIconKind.FolderOutline : null,
            }, node)));
            if (open) AddFolders(node, source, depth + 1);
        }
    }

    /// <summary>The arrow before a source or a folder: its folders open under it, or close.</summary>
    public void ToggleFolders(SidebarEntry entry)
    {
        var place = (entry.Id, entry.Folder);
        if (!_openFolders.Remove(place)) _openFolders.Add(place);
        SaveOpenFolders();
        BuildSidebar();
    }

    /// <summary>Opens the folders above a place, so it is in sight on the left.</summary>
    private void OpenTo(long sourceId, string folder)
    {
        _openFolders.Add((sourceId, ""));
        var parts = folder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < parts.Length; i++) _openFolders.Add((sourceId, string.Join('/', parts.Take(i))));
        SaveOpenFolders();
    }

    private void SaveOpenFolders() =>
        _host.Db.SetSettingSoon("open_folders", string.Join('\n', _openFolders.Select(f => $"{f.SourceId}:{f.Folder}")));

    private void LoadOpenFolders()
    {
        foreach (var line in (_host.Db.GetSetting("open_folders") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.IndexOf(':') is > 0 and var colon && long.TryParse(line[..colon], out var id))
                _openFolders.Add((id, line[(colon + 1)..]));
    }

    /// <summary>Chooses a place on the left: a source, or a folder in it (opened to it).</summary>
    public void ShowFolder((long SourceId, string Folder) where)
    {
        if (where.Folder.Length > 0)
        {
            OpenTo(where.SourceId, where.Folder);
            BuildSidebar();
        }
        if (SidebarEntries.FirstOrDefault(e => e.Kind == SidebarKind.Source && e.Id == where.SourceId && e.Folder == where.Folder) is { } entry)
            SelectedSidebarItem = entry;
    }

    /// <summary>The progress of clones and of folders being added to a cloud folder, by MirrorScheduler's keys.</summary>
    private readonly Dictionary<string, CloneProgress> _clones = [];

    private CloneProgress ProgressOf(string key, string start)
    {
        if (!_clones.TryGetValue(key, out var progress)) _clones[key] = progress = new CloneProgress { Text = start };
        return progress;
    }

    private SidebarEntry MergeTarget(SidebarEntry entry, MergeInfo job)
    {
        var progress = ProgressOf(MirrorScheduler.MergeKey(job.SourceId), "adding");
        var failed = job.LastResult != null;
        progress.Text = failed ? "waits" : progress.Text == "waits" ? "adding" : progress.Text;
        return entry with
        {
            Progress = progress,
            ToolTip = $"{job.SourceName} is being added here" + (job.Subfolder.Length > 0 ? $", into the folder {job.Subfolder}." : "."),
            CloudIcon = failed ? MaterialIconKind.CloudAlertOutline : MaterialIconKind.CloudSyncOutline,
            CloudAttention = failed,
            CloudTip = failed ? "Adding a folder here could not go on. Click for why, or to stop it." : $"Adding {job.SourceName} here. Click to see how far it is, or to stop it.",
        };
    }

    private SidebarEntry CloneEntry(Source s, MirrorInfo mirror)
    {
        var progress = ProgressOf(MirrorScheduler.MirrorKey(mirror.Id), "copying");
        var waits = mirror.Gone > 0;
        var failed = !mirror.Enabled || mirror.LastResult is { } r && r != "OK";
        progress.Text = waits ? "waits" : failed ? "failed" : progress.Text is "waits" or "failed" ? "copying" : progress.Text;
        var where = $"{mirror.CloudName}, folder {mirror.Target}";
        return new SidebarEntry(SidebarKind.Clone, s.Id, _host.Cloud.CloneName(s.Name, mirror), "",
            $"Being copied to {where}. Once all files are there it is a source of its own; the folder {s.Name} on this computer is not touched.")
        {
            Progress = progress,
            CloudIcon = waits || failed ? MaterialIconKind.CloudAlertOutline : MaterialIconKind.CloudSyncOutline,
            CloudAttention = waits || failed,
            CloudTip = waits ? "Waits for you: click to decide about files deleted from the folder."
                : failed ? "The copy failed. Click for why, or to stop it."
                : "Click to see how far it is, or to stop it.",
        };
    }

    private void OnCopying(string key, Rclone.CopyProgress p)
    {
        if (_clones.TryGetValue(key, out var progress)) progress.Text = $"{p.Percent}%";
    }

    private SidebarEntry SourceEntry(Source s, bool away, long count, MirrorInfo? mirror)
    {
        var tip = away ? $"{s.Root} is not on this computer. Locate folder on its tab above the photos: say where it is now."
            : s.Kind == SourceKinds.Cloud ? $"In the cloud: files are fetched when opened ({s.Remote})" : s.Root;
        var locked = s.Protected && _host.Repo.ReadOnly.IsLocked(s.Id);
        var entry = new SidebarEntry(SidebarKind.Source, s.Id, away ? s.Name + " (not here)" : s.Name, count.ToString("N0"),
            tip + (locked ? "\nRead-only" : ""))
        {
            IsAway = away,
            IsLocked = locked,
            IsTurnedOff = s.Protected && !locked,
            CanUpload = _changeable.Contains(s.Id),
            IsCloud = s.Kind == SourceKinds.Cloud,
        };
        if (s.Kind == SourceKinds.Cloud)
            return s.ReadOnly
                ? entry with
                {
                    IconOverride = MaterialIconKind.CloudLockOutline, CloudIcon = MaterialIconKind.CloudLockOutline,
                    CloudTip = $"The backup of a folder on {s.HomeName ?? "another computer"}: here only for looking. Click to make this computer its home.",
                }
                : entry with
                {
                    IconOverride = MaterialIconKind.CloudOutline, CloudIcon = MaterialIconKind.CloudOutline,
                    CloudTip = "Lives in the cloud. Click to keep it on this computer too.",
                };
        if (mirror == null)
            return entry with { CloudIdle = true, CloudTip = "Back this folder up to a cloud, or clone it there..." };
        // Being cloned: the clone below shows it; this folder stays as it was.
        if (_host.Cloud.MoveRequested(mirror.Id))
            return entry with { CloudIdle = true, CloudTip = $"Being cloned to {mirror.CloudName}: see {s.Name} ({mirror.CloudName}) below. Nothing here is deleted." };
        if (mirror.Gone > 0 || !mirror.Enabled || mirror.LastResult is { } r && r != "OK")
            return entry with
            {
                CloudIcon = MaterialIconKind.CloudAlertOutline, CloudAttention = true,
                CloudTip = mirror.Gone > 0 ? $"{mirror.Gone:N0} files deleted here are still in the cloud. Click to decide." :
                    !mirror.Enabled ? "The backup stopped. Click for why." : "The last backup failed. Click for why.",
            };
        if (mirror.LastRunAt == null)
            return entry with { CloudIcon = MaterialIconKind.CloudSyncOutline, CloudTip = $"The first backup to {mirror.CloudName} is running." };
        return entry with { CloudIcon = MaterialIconKind.CloudCheckOutline, CloudDone = true, CloudTip = $"Backed up to {mirror.CloudName}. Click for more." };
    }

    /// <summary>Something waits for the user in the backups: said in the status bar while nothing runs.</summary>
    private string CloudSummary()
    {
        var mirrors = _host.Cloud.Mirrors();
        var gone = mirrors.Sum(m => m.Gone);
        var failed = mirrors.Count(m => !m.Enabled || m.LastResult is { } r && r != "OK");
        return gone > 0 ? $"{gone:N0} {(gone == 1 ? "file deleted here is" : "files deleted here are")} still in the cloud: click the orange cloud of the folder."
            : failed > 0 ? "A backup needs a look: click the orange cloud of the folder." : "";
    }

    /// <summary>A backup ran, a folder cloned to the cloud or got a home here: the sidebar shows it, copies get their twins' analysis.</summary>
    public void OnCloudChanged()
    {
        RebuildSidebar();
        if (MirrorText.Length == 0 || !MirrorText.StartsWith("Backing up", StringComparison.Ordinal) && !MirrorText.StartsWith("Cloning", StringComparison.Ordinal) && !MirrorText.StartsWith("Adding", StringComparison.Ordinal))
            MirrorText = CloudSummary();
        _host.Indexer.Wake();
    }

    // ---- read-only sources ----

    public ReadOnlyLock ReadOnly => _host.Repo.ReadOnly;

    /// <summary>A source became read-only or not: its row (lock, menu) and its window show it.</summary>
    public void OnReadOnlyChanged() => RebuildSidebar();

    public SourceCloudViewModel CreateSourceCloudViewModel(long sourceId)
    {
        var vm = new SourceCloudViewModel(_host, sourceId);
        vm.SourcesChanged += OnCloudChanged;
        return vm;
    }

    private void RefreshSidebarCounts()
    {
        // Rebuilding keeps the selection; the counts are cheap queries.
        RebuildSidebar();
    }

    partial void OnSelectedSidebarItemChanged(object? oldValue, object? newValue)
    {
        if (_rebuilding) return;
        // Another place chosen alone: the folders chosen with the last one are not with it any more.
        if (!_choosingFolders && newValue is SidebarEntry && _moreFolders.Count > 0)
        {
            _moreFolders = [];
            _foldersChanged = true;
        }
        if (newValue is SidebarHeader || newValue == null)
        {
            // Headers are not scopes; stay where we were.
            var scope = _scope;
            Dispatcher.UIThread.Post(() => SelectedSidebarItem = SidebarEntries.FirstOrDefault(e => e.SamePlace(scope)));
            return;
        }
        if (newValue is not SidebarEntry entry) return;
        var same = entry.SamePlace(_scope) && !_foldersChanged;
        _foldersChanged = false;
        _scope = entry;
        UpdateScopeBanner();
        OnPropertyChanged(nameof(IsBucketScope));
        OnPropertyChanged(nameof(IsCloudScope));
        OnPropertyChanged(nameof(IsPersonScope));
        // Another place than a folder in the cloud: the upload view has nothing to show there.
        if (UploadPanel && !IsCloudScope) UploadPanel = false;
        OnPropertyChanged(nameof(ShowUploadPanel));
        if (!same) ShowPersonFaces = false;
        OnPropertyChanged(nameof(IsGridMode));
        OnPropertyChanged(nameof(ShowGroupTree));
        OnPropertyChanged(nameof(ShowPreviewPanel));
        OnPropertyChanged(nameof(IsGroupsMode));
        OnPropertyChanged(nameof(IsReviewMode));
        OnPropertyChanged(nameof(IsPeopleScreen));
        OnPropertyChanged(nameof(IsActivityMode));
        OnPropertyChanged(nameof(IsMemoriesMode));
        OnPropertyChanged(nameof(ShowsResults));
        // The page of what is going on reads often while it is shown, rarely otherwise.
        Activity.Watch(entry.Kind == SidebarKind.Activity);
        if (_starting || same) return;
        if (entry.Kind == SidebarKind.Activity)
        {
            _ = Activity.Jobs.ReloadAsync();
            return;
        }
        if (entry.Kind == SidebarKind.Memories)
        {
            var (person, source, folder, folders) = _memoriesFor;
            _memoriesFor = default;
            Memories.Open(person, source, folder, folders);
            return;
        }
        if (entry.Kind == SidebarKind.Groups)
        {
            People.LoadClusters();
            return;
        }
        if (entry.Kind == SidebarKind.Review)
        {
            People.LoadReview();
            return;
        }
        // A bucket opens whole and in its own order; a search left from before would hide part of it.
        if (entry.Kind == SidebarKind.Bucket && SearchText.Length > 0)
        {
            SearchText = "";
            _searchDebounce.Stop();
        }
        _ = RunSearchAsync(keepSelection: false);
    }

    private SidebarEntry? _scope;
    private bool _rebuilding;

    // ---- several folders chosen together (Ctrl or Shift on the left) ----

    /// <summary>The folders chosen with the one in CurrentScope: the photos and videos of all of them show together.</summary>
    private List<SidebarEntry> _moreFolders = [];
    private bool _choosingFolders;
    private bool _foldersChanged;

    /// <summary>All the folders chosen together, in their order on the left; one folder or another place: empty.</summary>
    public IReadOnlyList<SidebarEntry> ScopeFolders => _scope is { Kind: SidebarKind.Source } first && _moreFolders.Count > 0
        ? SidebarEntries.Where(e => e.SamePlace(first) || _moreFolders.Any(e.SamePlace)).ToList()
        : [];
    public bool IsSeveralFolders => _scope is { Kind: SidebarKind.Source } && _moreFolders.Count > 0;

    /// <summary>
    /// Folders chosen on the left with Ctrl or Shift: what is in any of them shows. The first stays the place the
    /// tabs are about; one folder alone is chosen as usual.
    /// </summary>
    public void ChooseFolders(SidebarEntry first, IReadOnlyList<SidebarEntry> folders)
    {
        var more = folders.Where(f => f.Kind == SidebarKind.Source && !f.SamePlace(first)).DistinctBy(f => (f.Id, f.Folder)).ToList();
        _foldersChanged = more.Count != _moreFolders.Count || more.Any(f => !_moreFolders.Any(f.SamePlace));
        _moreFolders = more;
        _choosingFolders = true;
        try
        {
            if (ReferenceEquals(SelectedSidebarItem, first)) OnSelectedSidebarItemChanged(first, first);
            else SelectedSidebarItem = first;
        }
        finally
        {
            _choosingFolders = false;
        }
        OnPropertyChanged(nameof(ScopeFolders));
        OnPropertyChanged(nameof(IsSeveralFolders));
    }

    /// <summary>The folders chosen together as places in the library (a folder inside another chosen one is in it already).</summary>
    public List<FolderRef> ScopeFolderRefs()
    {
        var all = ScopeFolders.Select(f => new FolderRef(f.Id, f.Folder)).ToList();
        return all.Where(f => !all.Any(o => o != f && o.SourceId == f.SourceId && (o.Folder.Length == 0 || f.Folder.StartsWith(o.Folder + "/", StringComparison.Ordinal))))
            .ToList();
    }

    // ---- folders prepared for watching ----

    /// <summary>
    /// The folders a Prepare button is about: all the ones chosen together when the entry is one of them (as Memories),
    /// otherwise the entry; only those in the cloud (a folder on this computer is here already).
    /// </summary>
    public List<FolderRef> PreparePlaces(SidebarEntry entry) =>
        (entry.Kind == SidebarKind.Source && ScopeFolders.Any(entry.SamePlace) ? ScopeFolderRefs() : [new FolderRef(entry.Id, entry.Folder)])
        .Where(f => _sources.FirstOrDefault(s => s.Id == f.SourceId)?.Kind == SourceKinds.Cloud).ToList();

    /// <summary>What preparing these folders means: how much, and how much room the disk has for it.</summary>
    public string PrepareQuestion(IReadOnlyList<FolderRef> places)
    {
        var (count, bytes) = _host.Prepared.Size(places);
        long free;
        try { free = new DriveInfo(Path.GetFullPath(_host.Paths.CacheDir)).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { free = -1; }
        var what = places.Count == 1 ? "This folder" : $"These {places.Count} folders";
        var text = $"{what}: {count:N0} photos and videos, about {Cloud.Rclone.SizeText(bytes)} to download" +
                   (free >= 0 ? $" ({Cloud.Rclone.SizeText(free)} free on the disk)." : ".");
        if (free >= 0 && bytes + (5L << 30) > free)
            text += " That is more than the disk has room for: what does not fit waits until space is freed.";
        return text + "\n\nEverything comes to this computer in the background (360 videos get their light copy for smooth playing), " +
               "so it then plays without waiting. It stays here until you release it, or until the disk runs short of space.";
    }

    public void Prepare(IReadOnlyList<FolderRef> places)
    {
        _host.Prepared.Add(places);
        RebuildSidebar();
        OnPreparedChanged();
    }

    public void Release(IReadOnlyList<FolderRef> places)
    {
        _host.Prepared.Release(places);
        RebuildSidebar();
        OnPreparedChanged();
    }

    /// <summary>The place shown on the left can be prepared (a cloud folder), or is prepared already: the ribbon's button.</summary>
    public bool ScopeCanPrepare => CurrentScope is { Kind: SidebarKind.Source, IsCloud: true };
    public bool ScopeIsPrepared => CurrentScope is { Kind: SidebarKind.Source } s && _host.Prepared.Covers(new FolderRef(s.Id, s.Folder));
    public string ScopePrepareText => ScopeIsPrepared ? "Release prepared copy" : "Prepare for watching";
    public string ScopePrepareTip => ScopeIsPrepared
        ? "It stops being kept on this computer: the space goes back to the disk as the cache needs it. Prepare it again any time."
        : "Brings everything in it to this computer in the background (360 videos get their light copy), so in the evening it plays without waiting. " +
          "With Ctrl or Shift on the left, more folders go with it.";

    private void OnPreparedChanged()
    {
        foreach (var name in (string[])[nameof(ScopeCanPrepare), nameof(ScopeIsPrepared), nameof(ScopePrepareText), nameof(ScopePrepareTip)])
            OnPropertyChanged(name);
    }

    public SidebarEntry? CurrentScope => _scope;
    public bool IsBucketScope => CurrentScope?.Kind == SidebarKind.Bucket;

    // ---- changing folders that live in the cloud: uploading into them, moving and deleting ----

    /// <summary>The uploads and changes in the cloud the user asked for: how far they are, what did not go.</summary>
    public CloudJobsViewModel CloudJobs { get; }

    /// <summary>Everything done in the background: now, next and before, each with its own Pause.</summary>
    public ActivityViewModel Activity { get; }

    /// <summary>The sources in the cloud that can be changed from here now (not a computer's backup, not read-only).</summary>
    private HashSet<long> _changeable = [];

    /// <summary>The folder shown lives in the cloud and can be changed: its own actions show (upload, move, delete).</summary>
    public bool IsCloudScope => CurrentScope is { Kind: SidebarKind.Source, CanUpload: true } && IsGridMode && !IsSeveralFolders;

    // ---- the ribbon: its tabs for what is chosen on the left ----

    /// <summary>A folder on a disk (or a computer's backup, a clone on its way): its tab, Folder.</summary>
    public bool IsFolderTab => !IsSeveralFolders && CurrentScope is { Kind: SidebarKind.Source, CanUpload: false } or { Kind: SidebarKind.Clone };
    /// <summary>A folder that lives in the cloud and can be changed: its tab, Cloud folder.</summary>
    public bool IsCloudFolderTab => !IsSeveralFolders && CurrentScope is { Kind: SidebarKind.Source, CanUpload: true };
    /// <summary>Several folders chosen together: their own tab, Folders, with what can be done with all of them.</summary>
    public bool IsFoldersTab => IsSeveralFolders;
    /// <summary>The title of the tab of what is chosen on the left: what it is and its name.</summary>
    public string ScopeTabTitle => IsSeveralFolders ? $"Folders: {string.Join(", ", ScopeFolders.Select(f => f.Name))}" : CurrentScope switch
    {
        { Kind: SidebarKind.Source, CanUpload: true } s => $"Cloud folder: {(s.IsSubfolder ? s.ToolTip : s.Name)}",
        { Kind: SidebarKind.Source, IsSubfolder: true } s => $"Folder: {s.ToolTip}",
        { Kind: SidebarKind.Source or SidebarKind.Clone } s => $"Folder: {s.Name}",
        { Kind: SidebarKind.Bucket } s => $"Bucket: {s.Name}",
        { Kind: SidebarKind.Person } s => $"Person: {s.Name}",
        { Kind: SidebarKind.Groups } => "Who is this?",
        { Kind: SidebarKind.Activity } => "What is going on",
        _ => "",
    };
    public bool HasScopeTab => ScopeTabTitle.Length > 0;
    /// <summary>The name of the person shown, for "Not Greta".</summary>
    public string NotThisPersonText => CurrentScope is { Kind: SidebarKind.Person } p ? $"Not {p.Name}" : "Not this person";


    public bool HasApplePhotos => ApplePhotosOriginals() != null;

    /// <summary>What the panel under or right of the thumbnails shows: its tab (Photo, Video) has the viewer's tools.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPanelPlayer))] private PlayerViewModel? _panelPlayer;
    public bool HasPanelPlayer => PanelPlayer != null;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            // Said whenever another place is chosen on the left, or the same one is made again (read-only turned on).
            case nameof(IsCloudScope):
                foreach (var name in (string[])[nameof(CurrentScope), nameof(IsFolderTab), nameof(IsCloudFolderTab), nameof(IsFoldersTab), nameof(ScopeTabTitle),
                             nameof(HasScopeTab), nameof(NotThisPersonText), nameof(ScopeCanPrepare), nameof(ScopeIsPrepared), nameof(ScopePrepareText),
                             nameof(ScopePrepareTip)])
                    base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(name));
                break;
        }
    }

    /// <summary>Where things put "here" go: the folder shown; null when that is not a folder in the cloud.</summary>
    public (long SourceId, string Folder)? CurrentCloudFolder() =>
        CurrentScope is { Kind: SidebarKind.Source, CanUpload: true } scope ? (scope.Id, scope.Folder) : null;

    public CloudPutViewModel PutUpload(IReadOnlyList<string> paths, (long SourceId, string Folder)? where) =>
        CloudPutViewModel.Upload(_host, paths, where?.SourceId, where?.Folder);

    // ---- uploading by dragging: the folders on the left, a browser of this computer (or another storage) on the right ----

    /// <summary>The upload view is on: the browser to drag from beside the photos, onto the folders on the left.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUploadPanel))] private bool _uploadPanel;
    public bool ShowUploadPanel => UploadPanel && IsCloudScope;
    /// <summary>This computer's folders and files, or another storage's; made when first shown.</summary>
    [ObservableProperty] private FileBrowserViewModel? _browser;
    /// <summary>While something is dragged: where it would go.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UploadHint))] private string _dropHint = "";
    /// <summary>What the upload view says above the browser: how it works, or where the dragged things would go.</summary>
    public string UploadHint => DropHint.Length > 0 ? DropHint
        : "Drag files or folders from here onto a folder on the left (or onto the photos: into the folder shown). It asks once, then runs in the background.";
    [RelayCommand]
    private void ToggleUpload() => UploadPanel = !UploadPanel;

    partial void OnUploadPanelChanged(bool value)
    {
        if (value) Browser ??= new FileBrowserViewModel(_host);
    }

    /// <summary>Opens the Upload panel at a folder (from the menu of a source or a folder on the left).</summary>
    public void OpenUpload((long SourceId, string Folder) where)
    {
        if (!_changeable.Contains(where.SourceId)) return;
        ShowFolder(where);
        UploadPanel = true;
    }

    /// <summary>A new folder on the left; it is made in the cloud when the first file is put into it.</summary>
    public string? NewFolder((long SourceId, string Folder) parent, string name)
    {
        name = CloudService.CleanFolder(name);
        if (name.Length == 0) return "Type the folder's name.";
        var folder = CloudService.Join(parent.Folder, name);
        _newFolders.Add((parent.SourceId, folder));
        ShowFolder((parent.SourceId, folder));
        return null;
    }

    public ConnectStorageViewModel CreateConnectStorageViewModel()
    {
        var vm = new ConnectStorageViewModel(_host);
        vm.Connected += cloud => Browser?.Connected(cloud);
        return vm;
    }

    /// <summary>A place in words: "Photos / 2024 / Ski".</summary>
    public string PlaceWords((long SourceId, string Folder) where)
    {
        var name = _sources.FirstOrDefault(s => s.Id == where.SourceId)?.Name ?? "";
        return where.Folder.Length == 0 ? name : $"{name} / {where.Folder.Replace("/", " / ")}";
    }

    /// <summary>
    /// What a drop onto a folder would do, asked before it starts: a folder is easily dropped one row off, and a folder
    /// dropped onto the folder of the same name ends up inside it.
    /// </summary>
    public string DropQuestion(IReadOnlyList<(string Name, bool IsFolder)> what, string from, (long SourceId, string Folder) where)
    {
        var into = PlaceWords(where);
        var folders = what.Where(w => w.IsFolder).Select(w => w.Name).ToList();
        var files = what.Count - folders.Count;
        var named = what.Count == 1 ? $"the {(folders.Count == 1 ? "folder" : "file")} {what[0].Name}"
            : string.Join(" and ", new[] { (folders.Count, "folder"), (files, "file") }.Where(p => p.Item1 > 0)
                .Select(p => $"{p.Item1:N0} {p.Item2}{(p.Item1 == 1 ? "" : "s")}"));
        var text = $"Copy {named} from {from} into {into}?";
        if (folders.Count > 0)
            text += "\n\nAfterwards: " + string.Join(", ", folders.Take(3).Select(f => $"{into} / {f}")) + (folders.Count > 3 ? ", ..." : "") + ".";
        var last = where.Folder[(where.Folder.LastIndexOf('/') + 1)..];
        if (folders.FirstOrDefault(f => last.Length > 0 && string.Equals(f, last, StringComparison.CurrentCultureIgnoreCase)) is { } same)
            text += $"\n\nThe folder {same} goes into a folder that is called {same} too. To put it beside it, drop it onto the folder above.";
        return text;
    }

    /// <summary>
    /// A job asked for by the user: the card above the photos shows at once, the job is written to the library in the
    /// background. That write waits while the analysis writes, and the drop looked like nothing happened for seconds.
    /// </summary>
    private async Task<string?> StartJobAsync(string what, Action start)
    {
        CloudJobs.Starting($"{what}: starting...");
        var error = await Task.Run(() => Try(start));
        // On the list now (the card goes on with it), or not started (the reason is said).
        CloudJobs.Started();
        return error;
    }

    /// <summary>Dragged out of the browser and dropped onto a folder: uploaded (or copied from the other storage) there, in the background.</summary>
    public Task<string?> DropAsync(BrowseDrag drag, (long SourceId, string Folder) where) =>
        StartJobAsync($"{(drag.Cloud == null ? "Upload" : "Copy")} into {PlaceWords(where)}", () =>
    {
        if (drag.Cloud is not { } cloud)
        {
            _host.Jobs.Upload(where.SourceId, where.Folder, drag.Entries.Select(e => e.LocalPath!).ToList());
            return;
        }
        // A folder of the other storage goes with its name, like a folder of this computer; files go straight in.
        foreach (var folder in drag.Entries.Where(e => e.IsFolder))
            _host.Jobs.Import(where.SourceId, CloudService.Join(where.Folder, folder.Name), CloudService.Join(drag.Remote, folder.Name),
                $"{drag.Where}/{folder.Name} ({cloud.Name})".TrimStart('/'));
        var files = drag.Entries.Where(e => !e.IsFolder).Select(e => e.Name).ToList();
        if (files.Count > 0) _host.Jobs.ImportFiles(where.SourceId, where.Folder, drag.Remote, files, $"{drag.Where} ({cloud.Name})");
    });

    /// <summary>The selected photos dragged onto a folder (after the user confirmed it): they move there.</summary>
    public Task<string?> MoveSelectionAsync((long SourceId, string Folder) where)
    {
        var selected = SelectedTiles().Select(t => t.Item).DistinctBy(i => i.Id).ToList();
        return StartJobAsync($"Move into {PlaceWords(where)}", () =>
        {
            foreach (var from in selected.GroupBy(i => i.SourceId))
            {
                // Those that are in that folder already stay.
                var files = from.Select(i => i.RelPath).Where(p => from.Key != where.SourceId || CloudService.Join(where.Folder, p[(p.LastIndexOf('/') + 1)..]) != p).ToList();
                if (files.Count > 0) _host.Jobs.Move(from.Key, files, where.SourceId, where.Folder);
            }
        });
    }

    /// <summary>Files dragged in from the file manager onto a folder: uploaded there.</summary>
    public Task<string?> DropAsync(IReadOnlyList<string> paths, (long SourceId, string Folder) where) =>
        StartJobAsync($"Upload into {PlaceWords(where)}", () => _host.Jobs.Upload(where.SourceId, where.Folder, paths));

    public CloudPutViewModel PutMoveFolder(SidebarEntry folder) => CloudPutViewModel.MoveFolder(_host, folder.Id, folder.Folder);

    /// <summary>The selection to move, with the folder of the first one chosen to start from.</summary>
    public CloudPutViewModel PutMoveSelection()
    {
        var items = SelectedTiles().Select(t => t.Item).DistinctBy(i => i.Id).ToList();
        var first = items[0];
        var folder = first.RelPath.Contains('/') ? first.RelPath[..first.RelPath.LastIndexOf('/')] : "";
        return CloudPutViewModel.MoveFiles(_host, items.Select(i => (i.SourceId, i.RelPath)).ToList(), first.SourceId, folder);
    }

    public int SelectedCount => SelectedTiles().Select(t => t.Item.Id).Distinct().Count();

    /// <summary>Why the selection cannot be moved or deleted from here; null when it can.</summary>
    public string? SelectionProblem()
    {
        var sources = SelectedTiles().Select(t => t.Item.SourceId).Distinct().ToList();
        if (sources.Count == 0) return "Select the photos or videos first: click one, Ctrl+click more, Shift+click a range, Ctrl+A all.";
        foreach (var id in sources.Where(id => !_changeable.Contains(id)))
        {
            var source = _sources.FirstOrDefault(s => s.Id == id);
            return source == null ? "The folder is not in the library any more."
                : source.Kind != SourceKinds.Cloud ? $"\"{source.Name}\" is a folder on a computer. Move or delete its files there, in the file manager: MomentFinder follows."
                : source.ReadOnly ? $"\"{source.Name}\" is the backup of a folder on {source.HomeName ?? "another computer"}: only that computer changes it."
                : $"\"{source.Name}\" is read-only. Turn read-only off first: on its tab above the photos.";
        }
        return null;
    }

    /// <summary>After the user confirmed it: the selection is deleted in the cloud, for good.</summary>
    public string? DeleteSelection()
    {
        try
        {
            foreach (var from in SelectedTiles().Select(t => t.Item).DistinctBy(i => i.Id).GroupBy(i => i.SourceId))
                _host.Jobs.Delete(from.Key, from.Select(i => i.RelPath).ToList());
            return null;
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
    }

    /// <summary>After the user confirmed it: the folder is deleted in the cloud with everything in it.</summary>
    public string? DeleteFolder(SidebarEntry folder) => Try(() => _host.Jobs.DeleteFolder(folder.Id, folder.Folder));

    /// <summary>The folder gets another name, where it is.</summary>
    public string? RenameFolder(SidebarEntry folder, string name)
    {
        name = CloudService.CleanFolder(name.Replace('/', ' ').Replace('\\', ' '));
        if (name.Length == 0) return "Type the new name.";
        var parent = folder.Folder.Contains('/') ? folder.Folder[..folder.Folder.LastIndexOf('/')] : "";
        return Try(() => _host.Jobs.MoveFolder(folder.Id, folder.Folder, folder.Id, CloudService.Join(parent, name)));
    }

    private static string? Try(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
    }

    [ObservableProperty] private bool _isLibraryEmpty;

    private MediaFilter ScopeFilter() => WithDates(CurrentScope switch
    {
        { Kind: SidebarKind.Source } when IsSeveralFolders => new MediaFilter { Folders = ScopeFolderRefs() },
        { Kind: SidebarKind.Source or SidebarKind.Clone } e => new MediaFilter { SourceId = e.Id, Folder = e.Folder },
        { Kind: SidebarKind.Best } => new MediaFilter { BestMoments = true, Kind = MediaKind.Video },
        { Kind: SidebarKind.Bucket } e => new MediaFilter { BucketId = e.Id },
        { Kind: SidebarKind.Person } e => new MediaFilter { PersonIds = [e.Id] },
        _ => new MediaFilter(),
    });

    public void AddSource(string folder)
    {
        var name = new DirectoryInfo(folder).Name;
        if (_host.Repo.ListSources().Any(s => string.Equals(s.Root, folder, StringComparison.Ordinal)))
            return;
        var source = _host.Repo.AddSource(SourceKinds.Local, folder, string.IsNullOrEmpty(name) ? folder : name);
        RebuildSidebar();
        SelectedSidebarItem = SidebarItems.OfType<SidebarEntry>().First(e => e.Kind == SidebarKind.Source && e.Id == source.Id);
        _host.Indexer.RequestScan();
    }

    /// <summary>The library of another computer being copied here, or just put in place.</summary>
    public LibraryCopyViewModel LibraryCopy { get; }

    public LibraryCloudViewModel CreateLibraryCloudViewModel() => new(_host, LibraryCopy);

    public AddCloudFolderViewModel CreateAddCloudFolderViewModel()
    {
        var vm = new AddCloudFolderViewModel(_host);
        vm.Added += id =>
        {
            RebuildSidebar();
            SelectedSidebarItem = SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Source && e.Id == id);
        };
        return vm;
    }

    /// <summary>
    /// macOS: the originals of the Photos app (iCloud Photos with "Download Originals to this Mac") as a
    /// source. Reading them needs Full Disk Access or the Photos permission for MomentFinder.
    /// </summary>
    public static string? ApplePhotosOriginals()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Pictures", "Photos Library.photoslibrary", "originals");
        return Directory.Exists(path) ? path : null;
    }

    public void AddApplePhotos()
    {
        if (ApplePhotosOriginals() is not { } path) return;
        AddSource(path);
        RenameSourceToPhotos(path);
    }

    private void RenameSourceToPhotos(string path)
    {
        using var c = _host.Db.Open();
        Dapper.SqlMapper.Execute(c, "UPDATE source SET name='Apple Photos' WHERE root=@path", new { path });
        RebuildSidebar();
    }

    /// <summary>The folder of a source is somewhere else on this computer: the same files are found there again.</summary>
    public void RelocateSource(SidebarEntry entry, string folder)
    {
        _host.Repo.SetSourceRoot(entry.Id, folder);
        RebuildSidebar();
        _host.Indexer.RequestScan();
    }

    public void RemoveSource(SidebarEntry entry)
    {
        _host.Repo.RemoveSource(entry.Id);
        RebuildSidebar();
        if (SelectedSidebarItem is SidebarEntry { Kind: SidebarKind.Source } e && e.Id == entry.Id)
            SelectedSidebarItem = SidebarItems.OfType<SidebarEntry>().First();
        _ = RunSearchAsync(keepSelection: false);
    }

    /// <summary>One folder read again now (its Scan again); the others are not listed again.</summary>
    public void Rescan(SidebarEntry source) => _host.Indexer.RequestScan(source.Id);

    partial void OnShowPersonFacesChanged(bool value)
    {
        OnPropertyChanged(nameof(IsGridMode));
        OnPropertyChanged(nameof(ShowGroupTree));
        OnPropertyChanged(nameof(ShowPreviewPanel));
        if (value && CurrentScope is { Kind: SidebarKind.Person } p) People.LoadPerson(p.Id);
    }

    public void RenamePerson(SidebarEntry entry, string name) => People.RenamePerson(entry.Id, name);

    public void DeletePerson(SidebarEntry entry)
    {
        People.DeletePerson(entry.Id);
        SelectedSidebarItem = SidebarItems.OfType<SidebarEntry>().First();
    }

    public Bucket CreateBucket(string name)
    {
        var bucket = _host.Buckets.Create(UniqueBucketName(name));
        RebuildSidebar();
        ActiveBucket = Buckets.First(b => b.Id == bucket.Id);
        return bucket;
    }

    private string UniqueBucketName(string name)
    {
        var existing = _host.Buckets.List().Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name.Trim();
        for (var n = 2; existing.Contains(candidate); n++) candidate = $"{name.Trim()} {n}";
        return candidate;
    }

    public void RenameBucket(SidebarEntry entry, string name)
    {
        _host.Buckets.Rename(entry.Id, UniqueBucketName(name));
        RebuildSidebar();
    }

    public void DeleteBucket(SidebarEntry entry)
    {
        _host.Buckets.Delete(entry.Id);
        if (ActiveBucket?.Id == entry.Id) ActiveBucket = null;
        RebuildSidebar();
        _ = RunSearchAsync(keepSelection: false);
    }

    partial void OnActiveBucketChanged(Bucket? value)
    {
        if (_rebuilding) return;
        if (!_starting) _host.Db.SetSettingSoon("active_bucket", value?.Id.ToString());
        MarkBucketMembership();
    }

    private void MarkBucketMembership()
    {
        var ids = ActiveBucket is { } b ? _host.Buckets.MediaIds(b.Id) : [];
        foreach (var t in Tiles) t.InBucket = ids.Contains(t.Item.Id);
    }

    /// <summary>B: the selection goes to the active bucket (a new one is made when there is none).</summary>
    [RelayCommand]
    private void AddSelectionToBucket()
    {
        var items = SelectedTiles().Select(t => t.Item.Id).ToList();
        if (items.Count == 0) return;
        AddToBucket(items);
    }

    /// <summary>A photo or video was turned (also the same file elsewhere in the library): the ids, and how it is turned now.</summary>
    public event Action<IReadOnlyCollection<long>, int>? ItemTurned;

    /// <summary>
    /// The user turns a photo or video that lies on its side (degrees clockwise). Kept, shown so in the viewers and
    /// the tiles at once, said to the other computers, and its people are looked for again on the turned picture.
    /// </summary>
    public void Rotate(MediaItem item, int rotation)
    {
        var ids = _host.Repo.SetRotation(item.Id, rotation).ToHashSet();
        rotation = Media.QuarterTurn.Normal(rotation);
        item.Rotation = rotation;
        foreach (var t in Tiles.Where(t => ids.Contains(t.Item.Id)))
        {
            t.Item.Rotation = rotation;
            t.Turned();
        }
        ItemTurned?.Invoke(ids, rotation);
        _host.Indexer.Wake();
    }

    public void AddToBucket(IReadOnlyList<long> mediaIds)
    {
        if (ActiveBucket == null)
        {
            if (Buckets.Count > 0) ActiveBucket = Buckets[0];
            else CreateBucket("Photo book");
        }
        var bucketId = ActiveBucket!.Id;
        _host.Buckets.Add(bucketId, mediaIds);
        RebuildSidebar();
        MarkBucketMembership();
        if (CurrentScope is { Kind: SidebarKind.Bucket } s && s.Id == bucketId)
            _ = RunSearchAsync(keepSelection: true);
    }

    public bool IsInActiveBucket(long mediaId) => ActiveBucket is { } b && _host.Buckets.MediaIds(b.Id).Contains(mediaId);

    /// <summary>Delete in a bucket view: takes the selection out of the bucket (the files stay).</summary>
    [RelayCommand]
    private void RemoveSelectionFromBucket()
    {
        if (CurrentScope is not { Kind: SidebarKind.Bucket } scope) return;
        var ids = SelectedTiles().Select(t => t.Item.Id).ToList();
        if (ids.Count == 0) return;
        _host.Buckets.Remove(scope.Id, ids);
        RebuildSidebar();
        _ = RunSearchAsync(keepSelection: false);
    }

    /// <summary>Ctrl+Left / Ctrl+Right in a bucket view: moves the selection within the bucket order.</summary>
    public void MoveSelectionInBucket(int delta)
    {
        if (CurrentScope is not { Kind: SidebarKind.Bucket } scope) return;
        var list = Tiles.ToList();
        var selected = list.Where(t => t.IsSelected).ToList();
        if (selected.Count == 0) return;
        var ordered = delta < 0 ? selected : Enumerable.Reverse(selected).ToList();
        foreach (var t in ordered)
        {
            var i = list.IndexOf(t);
            var j = i + delta;
            if (j < 0 || j >= list.Count || list[j].IsSelected) continue;
            (list[i], list[j]) = (list[j], list[i]);
        }
        _host.Buckets.Reorder(scope.Id, list.Select(t => t.Item.Id).ToList());
        Tiles = new ObservableCollection<TileViewModel>(list);
        _anchorIndex = Shown.IndexOf(selected[0]);
    }

    /// <summary>The bucket shown is copied out to the folder, numbered in its order; the downloads card says how far.</summary>
    public void ExportBucket(string targetDir)
    {
        if (CurrentScope is not { Kind: SidebarKind.Bucket } scope) return;
        Downloads.AddPlanned(_host.Buckets.PlanExport(scope.Id, targetDir, new ExportOptions()));
    }

    /// <summary>What Download saves: the selected photos and videos, each once.</summary>
    public List<MediaItem> SelectedItems() => SelectedTiles().Select(t => t.Item).DistinctBy(i => i.Id).ToList();

    // ---- search and results ----

    partial void OnSearchTextChanged(string value)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    [RelayCommand]
    private Task SearchNow()
    {
        _searchDebounce.Stop();
        return RunSearchAsync(keepSelection: false);
    }

    /// <summary>The cross in the search box: everything of the place shows again, at once.</summary>
    [RelayCommand]
    private Task ClearSearch()
    {
        SearchText = "";
        return SearchNow();
    }

    /// <summary>The results are being read or grouped for longer than a moment: the grid says so.</summary>
    [ObservableProperty] private bool _resultsLoading;
    /// <summary>What is being read: the place clicked, or the search.</summary>
    [ObservableProperty] private string _resultsLoadingText = "Loading...";
    private int _loads;

    private void LoadStarted()
    {
        _loads++;
        // Not for a blink: only what takes long enough to wonder whether anything happens.
        DispatcherTimer.RunOnce(() => ResultsLoading = _loads > 0, TimeSpan.FromMilliseconds(250));
    }

    private void LoadEnded()
    {
        if (--_loads == 0) ResultsLoading = false;
    }

    private async Task RunSearchAsync(bool keepSelection)
    {
        // What the user asked for is waited for; a refresh while the library is being read is not.
        if (!keepSelection)
        {
            ResultsLoadingText = !string.IsNullOrWhiteSpace(SearchText) ? "Searching..."
                : CurrentScope is { } scope ? $"Opening {scope.Name}..." : "Loading...";
            LoadStarted();
        }
        try
        {
            await SearchAsync(keepSelection);
        }
        finally
        {
            if (!keepSelection) LoadEnded();
        }
    }

    private async Task SearchAsync(bool keepSelection)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var text = SearchText;
        var scope = ScopeFilter();
        var hasText = !string.IsNullOrWhiteSpace(QueryParser.Parse(text, _host.Search.People).Text);
        if (hasText) ResultSummary = "Searching...";
        var best = CurrentScope?.Kind == SidebarKind.Best && !hasText;
        var old = Tiles;
        var bucket = ActiveBucket?.Id;
        // Everything that grows with the library is done off the UI thread (millions of photos): the search, the
        // tiles (the ones already shown kept with their thumbnails), the bucket marks.
        ObservableCollection<TileViewModel>? tiles;
        HashSet<long> inBucket = [];
        // The items the user turned (few): a tile kept from before learns a turn made on another computer.
        Dictionary<long, int> turned = [];
        int count;
        LibraryStats? stats = null;
        var started = DateTime.UtcNow;
        try
        {
            (tiles, count) = await Task.Run(() =>
            {
                var hits = _host.Search.Search(text, scope);
                foreach (var h in hits.Where(h => h.Item.Rotation != 0)) turned[h.Item.Id] = h.Item.Rotation;
                // How many photos the search knows at this moment (the sidebar's count may be a while old).
                if (hasText) stats = _host.Repo.Stats(Indexer.AnalysisVersion);
                cts.Token.ThrowIfCancellationRequested();
                // The same items in the same order: nothing changes (the tiles and their thumbnails stay).
                // (A photo moved to another folder is another item here: its tile knows where the file is.)
                if (keepSelection && hits.Count == old.Count &&
                    hits.Select(h => (h.Item.Id, h.Item.SourceId, h.Item.RelPath)).SequenceEqual(old.Select(t => (t.Item.Id, t.Item.SourceId, t.Item.RelPath))))
                    return ((ObservableCollection<TileViewModel>?)null, hits.Count);
                var places = new Dictionary<(long, int), (long, string)>();
                foreach (var h in hits) places.TryAdd((h.Item.Id, h.TimeMs), (h.Item.SourceId, h.Item.RelPath));
                var kept = keepSelection
                    ? old.Where(t => places.TryGetValue((t.Item.Id, t.StartMs), out var place) && place == (t.Item.SourceId, t.Item.RelPath))
                        .GroupBy(t => (t.Item.Id, t.StartMs)).ToDictionary(g => g.Key, g => g.First())
                    : [];
                var notes = best ? BestNotes() : null;
                inBucket = bucket is { } b ? _host.Buckets.MediaIds(b).ToHashSet() : [];
                var list = new List<TileViewModel>(hits.Count);
                // Tiles shown already are touched on the UI thread only (below); new ones are not shown yet.
                foreach (var h in hits)
                    list.Add(kept.GetValueOrDefault((h.Item.Id, h.TimeMs)) ?? new TileViewModel(h.Item, h.TimeMs) { Note = notes?.GetValueOrDefault(h.Item.Id) });
                return (new ObservableCollection<TileViewModel>(list), hits.Count);
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (cts.IsCancellationRequested) return;
        _lastSearch = DateTime.UtcNow - started;
        foreach (var t in tiles ?? old)
        {
            var rotation = turned.GetValueOrDefault(t.Item.Id);
            if (t.Item.Rotation == rotation) continue;
            t.Item.Rotation = rotation;
            t.Turned();
        }
        if (tiles != null)
        {
            foreach (var t in tiles)
            {
                if (!keepSelection) t.IsSelected = false;
                t.InBucket = inBucket.Contains(t.Item.Id);
            }
            Tiles = tiles;
            _anchorIndex = -1;
        }
        UpdateSummary(count, hasText, stats);
        if (!keepSelection) ResultsReset?.Invoke();
    }

    /// <summary>How long the last search took: a library of millions is not searched again every few seconds while it is indexed.</summary>
    private TimeSpan _lastSearch;

    /// <summary>For each video of Best moments: its score and its moments, when and who (to see why it is there).</summary>
    private Dictionary<long, string> BestNotes()
    {
        var names = _host.People.ListPersons().ToDictionary(p => p.Id, p => p.Name);
        static string At(int ms) => TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss");
        return InterestingMoments.Find(_host.Db).ToDictionary(v => v.MediaId, v =>
            $"Score {v.Score:0.0}\n" + string.Join("\n", v.Moments.Select(m =>
                $"{At(m.StartMs)} to {At(m.EndMs)}: {string.Join(", ", m.PersonIds.Select(id => names.GetValueOrDefault(id, "?")))} ({m.Score:0.0})")));
    }

    /// <summary>How many photos the search knew when the text search shown now ran.</summary>
    private long _searchKnew;

    private void UpdateSummary(int count, bool hasText, LibraryStats? stats)
    {
        _searchKnew = stats?.Analyzed ?? 0;
        var text = Format.Count(count, "item", "items");
        var wait = "";
        UpdateScopeBanner();
        if (CurrentScope?.Kind == SidebarKind.Best && !hasText)
            text = count == 0 ? "No best moments yet. They come with the people you name in your videos (Who is this?)."
                : Format.Count(count, "video", "videos");
        else if (hasText && !_host.Search.CanSearchText)
            text += " with these words in the file name. To search by what is in the picture, download the AI models (above).";
        else if (hasText)
        {
            text += " best matches";
            var phrase = QueryParser.Parse(SearchText, _host.Search.People).Text;
            var english = _host.Search.QueryPhrase(phrase);
            if (!string.Equals(english.Trim('.', ' '), phrase.Trim('.', ' '), StringComparison.OrdinalIgnoreCase))
                text += $" for \"{english.Trim('.', ' ').ToLowerInvariant()}\"";
            if (stats != null && stats.Analyzed < stats.Total)
            {
                text += $" (the AI has looked at {stats.Analyzed:N0} of {stats.Total:N0} so far, search again later for more)";
                if (count == 0)
                    wait = $"Nothing found yet: the search knows {stats.Analyzed:N0} of the {stats.Total:N0} photos and videos so far. " +
                           (IndexerPaused
                               ? "The background work is paused: press the button at the bottom left to go on."
                               : "The rest is being prepared now (the bottom of the window says how far it is). What is found will show here by itself.");
            }
        }
        SearchWaitText = wait;
        ResultSummary = text;
    }

    public IEnumerable<TileViewModel> SelectedTiles() => Tiles.Where(t => t.IsSelected);

    /// <summary>Click: select one; Ctrl: toggle; Shift: range from the last click.</summary>
    public void Select(TileViewModel tile, bool toggle, bool range)
    {
        var index = Shown.IndexOf(tile);
        if (index < 0) return;
        if (range && _anchorIndex >= 0)
        {
            var (a, b) = (Math.Min(_anchorIndex, index), Math.Max(_anchorIndex, index));
            if (!toggle)
                foreach (var t in Tiles) t.IsSelected = false;
            for (var i = a; i <= b; i++) Shown[i].IsSelected = true;
            return;
        }
        if (toggle)
            tile.IsSelected = !tile.IsSelected;
        else
        {
            foreach (var t in Tiles) t.IsSelected = false;
            tile.IsSelected = true;
        }
        _anchorIndex = index;
    }

    public void SelectAll()
    {
        foreach (var t in Tiles) t.IsSelected = true;
    }

    /// <summary>Keyboard navigation; returns the newly selected tile so the view can scroll to it.</summary>
    public TileViewModel? MoveSelection(int delta, bool extend) =>
        MoveSelectionTo(_anchorIndex >= 0 ? _anchorIndex + delta : 0, extend);

    /// <summary>Selects the tile at this place of the shown order (Up and Down: the view knows the rows).</summary>
    public TileViewModel? MoveSelectionTo(int index, bool extend)
    {
        if (Shown.Count == 0) return null;
        var to = Math.Clamp(index, 0, Shown.Count - 1);
        if (!extend)
            foreach (var t in Tiles) t.IsSelected = false;
        Shown[to].IsSelected = true;
        _anchorIndex = to;
        return Shown[to];
    }

    /// <summary>The last clicked or reached tile's place in the shown order; -1 when none.</summary>
    public int AnchorIndex => AnchorTile == null ? -1 : _anchorIndex;

    public TileViewModel? AnchorTile => _anchorIndex >= 0 && _anchorIndex < Shown.Count ? Shown[_anchorIndex] : null;

    // ---- playback ----

    /// <summary>Opens the viewer on one item; arrows go through the whole result.</summary>
    /// <summary>Full screen from the panel: the same moment, paused if the panel was paused.</summary>
    public void OpenAt(TileViewModel tile, int positionMs, bool paused)
    {
        var index = Shown.IndexOf(tile);
        if (index < 0) return;
        var player = CreatePlayer(Shown, index, autoPlay: false);
        if (positionMs > 0) player.ResumeAtMs = positionMs;
        player.PauseOnOpen = paused;
        PlayerRequested?.Invoke(player, true);
    }

    public void Open(TileViewModel tile)
    {
        var index = Shown.IndexOf(tile);
        if (index < 0) return;
        PlayerRequested?.Invoke(CreatePlayer(Shown, index, autoPlay: false), true);
    }

    /// <summary>Opens one item by id (from a face crop); a video at the moment of the crop, with the people boxes on.</summary>
    public void OpenMedia(long mediaId, int timeMs = 0, bool showPeople = false)
    {
        if (_host.Repo.Get(mediaId) is not { } item) return;
        var tile = timeMs > 0 ? new TileViewModel(item, timeMs) : Tiles.FirstOrDefault(t => t.Item.Id == mediaId) ?? new TileViewModel(item, 0);
        var player = CreatePlayer([tile], 0, autoPlay: false);
        // Opened to say who someone is: the boxes for this viewer, the remembered choice stays.
        if (showPeople) player.ShowPeopleHere();
        player.PauseOnOpen = showPeople;
        PlayerRequested?.Invoke(player, true);
    }

    /// <summary>Several photos (and video moments) in the viewer with the people boxes: to see who someone is when a crop is too small.</summary>
    public void OpenMoments(IEnumerable<(long MediaId, int TimeMs, long DetectionId)> moments)
    {
        var tiles = moments.Select(m => _host.Repo.Get(m.MediaId) is { } item ? new TileViewModel(item, m.TimeMs) { LookAt = m.DetectionId } : null)
            .OfType<TileViewModel>().ToList();
        if (tiles.Count == 0) return;
        var player = CreatePlayer(tiles, 0, autoPlay: false);
        player.ShowPeopleHere();
        player.PauseOnOpen = true;
        PlayerRequested?.Invoke(player, true);
    }

    // ---- memories ----

    /// <summary>Whose or which folder's memories the page opens with when it is chosen next.</summary>
    private (long? PersonId, long? SourceId, string? Folder, IReadOnlyList<FolderRef>? Folders) _memoriesFor;

    /// <summary>
    /// The page Memories: as it was left, or for a person (their memories) or a folder (the best of it in a few minutes).
    /// </summary>
    public void OpenMemories(long? personId = null, long? sourceId = null, string? folder = null, IReadOnlyList<FolderRef>? folders = null)
    {
        if (SidebarItems.OfType<SidebarEntry>().FirstOrDefault(e => e.Kind == SidebarKind.Memories) is not { } entry) return;
        if (IsMemoriesMode)
        {
            Memories.Open(personId, sourceId, folder, folders);
            return;
        }
        _memoriesFor = (personId, sourceId, folder, folders);
        SelectedSidebarItem = entry;
    }

    [RelayCommand]
    private void ShowMemories() => OpenMemories();

    /// <summary>The view opens the memories show: the player and the shots it plays.</summary>
    public event Action<MemoriesPlayerViewModel, IReadOnlyList<Shot>>? MemoriesPlayerRequested;

    /// <summary>
    /// The shots of Memories in the ordinary viewer, standing on one of them: each photo, of each video its chosen
    /// part (or the whole of it), with who is who, turning and the bucket.
    /// </summary>
    public void OpenMemoriesInViewer(IReadOnlyList<Shot> shots, int index)
    {
        var shotOf = new Dictionary<TileViewModel, Shot>(ReferenceEqualityComparer.Instance);
        var tiles = new List<TileViewModel>(shots.Count);
        foreach (var shot in shots)
        {
            var tile = new TileViewModel(shot.Item, shot.StartMs);
            shotOf[tile] = shot;
            tiles.Add(tile);
        }
        var entries = new Playlist(tiles, t => shotOf[t] is var s && s.IsVideo
            ? new PlaylistEntry(s.Item, s.StartMs, [(s.StartMs, s.EndMs)])
            : new PlaylistEntry(t.Item, 0));
        var chosen = new MomentChoice("Only the chosen moments", MomentKind.Match, []);
        var player = new PlayerViewModel(entries, Math.Clamp(index, 0, shots.Count - 1), autoPlay: false, new PlayerSettings(SlideSeconds, Volume), this,
            [new MomentChoice("Whole videos", MomentKind.Whole, []), chosen], chosen);
        PlayerRequested?.Invoke(player, true);
    }

    /// <summary>Plays the selection when there is more than one selected item, otherwise the whole result.</summary>
    [RelayCommand]
    private void PlayAll() => StartSlideshow(shuffle: false);

    [RelayCommand]
    private void Shuffle() => StartSlideshow(shuffle: true);

    private void StartSlideshow(bool shuffle)
    {
        var selected = SelectedTiles().ToList();
        var list = selected.Count > 1 ? Shown.Where(t => t.IsSelected).Distinct().ToList() : Shown.ToList();
        if (list.Count == 0) return;
        if (shuffle) list = list.OrderBy(_ => Random.Shared.Next()).ToList();
        PlayerRequested?.Invoke(CreatePlayer(list, 0, autoPlay: true), !OpenInPanel);
    }

    private PlayerViewModel CreatePlayer(IReadOnlyList<TileViewModel> tiles, int index, bool autoPlay)
    {
        var (personIds, names, hasText) = CurrentQuery();
        // Best moments: each video plays its moments worth watching (unless words were searched for).
        var best = CurrentScope?.Kind == SidebarKind.Best && !hasText
            ? InterestingMoments.Find(_host.Db).ToDictionary(v => v.MediaId, v => v.Moments.Select(m => (m.StartMs, m.EndMs)).ToList())
            : null;
        var entries = new Playlist(tiles, t => new PlaylistEntry(t.Item, t.StartMs,
            t.Item.IsVideo && hasText ? [(Math.Max(0, t.StartMs - 1000), t.StartMs + MatchMomentMs)]
            : best?.GetValueOrDefault(t.Item.Id)) { LookAt = t.LookAt });

        // What the videos can play: whole, the matching part, the best moments, the searched people, anybody else in them.
        var whole = new MomentChoice("Whole videos", MomentKind.Whole, []);
        var choices = new List<MomentChoice> { whole };
        if (hasText) choices.Add(new MomentChoice("Only the matching part", MomentKind.Match, []));
        if (best != null) choices.Add(new MomentChoice("Only the best moments", MomentKind.Match, []));
        if (personIds.Count > 1) choices.Add(new MomentChoice($"Only {string.Join(" + ", names)}", MomentKind.Person, personIds));
        var personNames = _host.People.ListPersons().ToDictionary(p => p.Id, p => p.Name);
        var videoIds = tiles.Where(t => t.Item.IsVideo).Select(t => t.Item.Id).ToList();
        // Who is in the videos only orders the choices (the viewer offers whoever is in the video it shows):
        // over a whole large library it is not worth the wait.
        if (videoIds.Count > 0)
            foreach (var id in personIds.Concat(videoIds.Count <= 5000 ? _host.People.PersonsIn(videoIds) : []).Distinct())
                if (personNames.TryGetValue(id, out var name))
                    choices.Add(new MomentChoice($"Only {name}", MomentKind.Person, [id]));
        // The best moments are what that list is for: they play first even after whole videos were chosen elsewhere.
        var initial = best != null ? choices.First(c => c.Kind == MomentKind.Match)
            : !VideoHighlightsOnly ? whole
            : personIds.Count > 0 ? choices.FirstOrDefault(c => c.Kind == MomentKind.Person && c.PersonIds.SequenceEqual(personIds)) ?? whole
            : hasText ? choices.First(c => c.Kind == MomentKind.Match) : whole;
        return new PlayerViewModel(entries, index, autoPlay, new PlayerSettings(SlideSeconds, Volume, _playbackRate, _loopVideos, _host.Db.GetSetting("show_people") == "1"), this,
            videoIds.Count > 0 ? choices : [whole], initial);
    }

    /// <summary>The viewer's volume, kept for the next time.</summary>
    public int Volume => int.TryParse(_host.Db.GetSetting("volume"), CultureInfo.InvariantCulture, out var v) ? v : 80;

    private double _playbackRate = 1;
    private bool _loopVideos;

    /// <summary>Slow motion and loop stay for the next viewer while the app runs (an analysis goes over several videos).</summary>
    public void RememberPlayback(double rate, bool loop) => (_playbackRate, _loopVideos) = (rate, loop);

    /// <summary>Who is who stays on for the next viewer and the next start, until it is switched off.</summary>
    public void RememberShowPeople(bool on) => _host.Db.SetSettingSoon("show_people", on ? "1" : "0");

    /// <summary>People boxes follow the people in a playing video, or show only on a paused one.</summary>
    public bool BoxesWhilePlaying
    {
        // Asked with every picture of a playing video: read from the library once.
        get => _boxesWhilePlaying ??= _host.Db.GetSetting("boxes_playing") != "0";
        set
        {
            _boxesWhilePlaying = value;
            _host.Db.SetSettingSoon("boxes_playing", value ? "1" : "0");
            OnPropertyChanged();
            OnPropertyChanged(nameof(BoxesOnlyPaused));
        }
    }

    private bool? _boxesWhilePlaying;

    public bool BoxesOnlyPaused
    {
        get => !BoxesWhilePlaying;
        set => BoxesWhilePlaying = !value;
    }

    public void SaveVolume(int volume) => _host.Db.SetSettingSoon("volume", volume.ToString(CultureInfo.InvariantCulture));

    /// <summary>A video found by a description: how long it plays from the matching frame.</summary>
    private const int MatchMomentMs = 12_000;

    /// <summary>The people of the search (named in the box or the person in the sidebar) and whether there is text to match.</summary>
    private (List<long> PersonIds, List<string> Names, bool HasText) CurrentQuery()
    {
        var query = QueryParser.Parse(SearchText, _host.Search.People);
        var personIds = QueryParser.ToFilter(query, ScopeFilter()).PersonIds.ToList();
        var names = _host.Search.People.Where(p => personIds.Contains(p.Id)).Select(p => p.Name).ToList();
        return (personIds, names, !string.IsNullOrWhiteSpace(query.Text) && _host.Search.CanSearchText);
    }

    partial void OnVideoHighlightsOnlyChanged(bool value) => _host.Db.SetSettingSoon("video_highlights", value ? "1" : "0");

    /// <summary>The viewer remembers whether the user wants whole videos or only the found moments.</summary>
    public void RememberMoments(bool onlyMoments) => VideoHighlightsOnly = onlyMoments;

    /// <summary>Where a clicked photo or video shows: full screen, or a panel under or right of the thumbnails.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OpenInPanel), nameof(ShowPreviewPanel), nameof(IsPreviewWindow), nameof(IsPreviewBelow), nameof(IsPreviewRight))]
    private PreviewMode _previewMode;

    public bool OpenInPanel => PreviewMode != PreviewMode.Window;
    public bool IsPreviewWindow => PreviewMode == PreviewMode.Window;
    public bool IsPreviewBelow => PreviewMode == PreviewMode.Below;
    public bool IsPreviewRight => PreviewMode == PreviewMode.Right;

    partial void OnPreviewModeChanged(PreviewMode value) => _host.Db.SetSettingSoon("open_in", value.ToString().ToLowerInvariant());

    [RelayCommand]
    private void SetPreviewMode(PreviewMode mode) => PreviewMode = mode;

    /// <summary>The left panel can be hidden for more room; its width is the user's.</summary>
    [ObservableProperty] private bool _sidebarVisible;

    partial void OnSidebarVisibleChanged(bool value) => _host.Db.SetSettingSoon("sidebar_hidden", value ? "0" : "1");

    [RelayCommand]
    private void ToggleSidebar() => SidebarVisible = !SidebarVisible;

    /// <summary>Sizes the user dragged (panels, sidebar), kept for the next start.</summary>
    public double? SavedSize(string key) =>
        double.TryParse(_host.Db.GetSetting(key), CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    public void SaveSize(string key, double value) => _host.Db.SetSettingSoon(key, value.ToString("0", CultureInfo.InvariantCulture));

    /// <summary>The panel shows this item of the results; arrows and clicks in the grid move it.</summary>
    public PlayerViewModel CreatePreview(int index) => CreatePlayer(Shown, index, autoPlay: false);

    // ---- background work ----

    // ---- the folder shown: being read, or empty ----
    [ObservableProperty] private bool _scopeBanner;
    [ObservableProperty] private string _scopeBannerText = "";
    /// <summary>The banner shows a progress bar (reading), not only words.</summary>
    [ObservableProperty] private bool _scopeBusy;
    [ObservableProperty] private double _scopeReadingProgress;
    [ObservableProperty] private bool _scopeReadingKnown;

    /// <summary>
    /// A folder read for the first time (thousands of photos from the cloud take a while) says how far it is, and an
    /// empty one why, above where its photos would be: not only in the status bar.
    /// </summary>
    /// <summary>The sources as the sidebar shows them (the indexer reports many times a second: no query for each).</summary>
    private List<Source> _sources = [];

    private void UpdateScopeBanner()
    {
        var st = _host.Indexer.Status;
        var source = CurrentScope is { Kind: SidebarKind.Source or SidebarKind.Clone } scope
            ? _sources.FirstOrDefault(s => s.Id == scope.Id) : null;
        if (source == null)
        {
            ScopeBanner = false;
            return;
        }
        var cloud = source.Kind == SourceKinds.Cloud;
        var away = CurrentScope?.IsAway == true;
        var scanned = st.Phase == IndexerPhase.Scanning && _host.Indexer.ScanningSourceId == source.Id;
        // A folder read before is only checked for new files, which takes seconds: the status bar says it. Here only
        // the first reading, and new files being read.
        var reading = scanned && (source.LastScanAt == null || st.Total > 0);
        // Another computer's backup is never read here: what is in it comes from that computer.
        var fromOthers = source.ReadOnly && MomentFinder.Sync.Catalog.KnownFromOthers(_host.Db, source);
        var waiting = !scanned && source.LastScanAt == null && !away && !fromOthers;
        var failed = waiting ? _host.Indexer.ScanFailure(source.Id) : null;
        var paused = waiting && _host.Indexer.Paused;
        var first = waiting && _host.Indexer.ScanningSourceId is { } other ? _sources.FirstOrDefault(s => s.Id == other) : null;
        var empty = !scanned && !waiting && Tiles.Count == 0 && !IsDateFiltered &&
                    string.IsNullOrWhiteSpace(QueryParser.Parse(SearchText, _host.Search.People).Text);
        ScopeBanner = reading || waiting || empty;
        ScopeBusy = reading || waiting && failed == null && !paused;
        ScopeReadingKnown = reading && st.Total > 0;
        ScopeReadingProgress = ScopeReadingKnown ? 100.0 * st.Done / st.Total : 0;
        var where = cloud ? source.Remote?[(source.Remote.IndexOf(':') + 1)..] : source.Root;
        ScopeBannerText =
            // A folder in the cloud shows all its files at once (known from the listing), a folder here as they are read.
            reading && st.Total > 0 ? $"Reading this folder{(cloud ? " from the cloud" : "")}: {st.Done:N0} of {st.Total:N0} files. " +
                                      (cloud ? "All of them are below already; their dates are made exact as they are read." : "What is read shows below as it comes.")
            : reading ? (cloud ? "Looking through the folder in the cloud (its folders inside too)..." : "Looking through the folder...")
            : failed != null ? $"{(cloud ? "The cloud did not let this folder be read now" : "This folder could not be read now")} ({failed}). It is tried again later."
            : paused ? "This folder is read when the work goes on: it is paused (the button at the bottom left)."
            : first != null ? $"This folder is read next: \"{first.Name}\" is being read first."
            : waiting && st.Phase != IndexerPhase.Idle ? $"This folder is read next, after this: {st.Message.TrimEnd('.', ' ')}."
            : waiting ? "This folder is read at the next look for new photos and videos."
            : fromOthers ? $"What is in this folder comes from {source.HomeName ?? "the computer it belongs to"}: its files show here once that computer has backed them up."
            : away ? $"The folder {source.Root} is not on this computer now."
            // A folder inside the source: empty because it is new, or everything was moved out of it.
            : CurrentScope is { IsSubfolder: true } folder ? (folder.CanUpload
                ? "Nothing in this folder yet. Upload above puts photos and videos into it: drag them onto it on the left or onto this place."
                : "No photos or videos in this folder.")
            : $"No photos or videos found in {where} (its folders inside too). If it is not the right folder, remove it and add the right one" +
              (source.Protected ? " (turn read-only off first)." : ".");
    }

    private void OnIndexerStatus(IndexerStatus st)
    {
        UpdateScopeBanner();
        IndexerPaused = st.Paused;
        IndexerBusy = st.Phase != IndexerPhase.Idle;
        IndexerProgress = st.Total > 0 ? 100.0 * st.Done / st.Total : 0;
        IndexerProgressKnown = st.Total > 0;
        IndexerText = Activity.OnIndexer(st);
        // The folders' marks on the left follow the analysis now and then: the search and the people steps finish
        // photos one by one and say nothing else, and a mark stayed on folders done hours before. At once when a
        // step ends.
        var stage = st.Phase == IndexerPhase.Idle ? WorkStage.None : st.Stage;
        if (stage != _countsStage || st.Done != _countsDone && DateTime.UtcNow - _countsAt > TimeSpan.FromMinutes(1))
        {
            _countsStage = stage;
            _countsDone = st.Done;
            _countsAt = DateTime.UtcNow;
            RefreshCounts();
        }
    }

    private WorkStage _countsStage;
    private int _countsDone;
    private DateTime _countsAt;

    [RelayCommand]
    /// <summary>All background work: the reading and analysis, and what goes to the cloud.</summary>
    private void TogglePause() => Activity.ToggleAll();

    private async Task LoadModelAsync()
    {
        var missing = ModelCatalog.All.Where(m => !_host.Models.IsInstalled(m)).ToList();
        if (missing.Count > 0)
        {
            var size = missing.Sum(m => m.TotalSize) / 1048576;
            AiSetupTitle = missing.Count == ModelCatalog.All.Count ? "Turn on the AI" : "Better AI";
            AiSetupText = missing.Count == ModelCatalog.All.Count
                ? $"Search by what is in the picture (skier, beach at sunset, birthday cake) and recognize people across the years. " +
                  $"The AI models are a one-time download of {size} MB, then everything runs offline on this computer."
                : $"New AI models are available: {string.Join(", ", missing.Select(m => m.Title))}. A download of {size} MB.";
            ModelText = "";
            CanDownloadModel = true;
        }
        if (missing.Count == ModelCatalog.All.Count) return;
        ModelText = "Loading the AI models...";
        try
        {
            // The models are loaded where they will work: the threads a model starts for itself take over the
            // low priority there (on Linux).
            var scene = await BackgroundWork.RunQuiet(_host.TryLoadSceneModel);
            if (await Task.Run(_host.TryLoadPlaces)) RebuildGroups();
            var people = await BackgroundWork.RunQuiet(_host.TryLoadPeopleModel);
            var parts = new List<string>();
            if (scene) parts.Add("search");
            if (people) parts.Add("people");
            var device = _host.SceneModel?.Device ?? _host.PeopleModel?.Device;
            // CPU, or the graphics card (DirectML, CUDA, CoreML).
            var where = device == null ? "" : device.Contains("CPU", StringComparison.OrdinalIgnoreCase) ? " on the processor" : " on the graphics card";
            ModelText = $"AI ready: {string.Join(", ", parts)}{where}" + (missing.Count > 0 ? ", more after the download" : "");
            CanDownloadModel = missing.Count > 0;
            // The folders' marks count what the loaded models still have to do
            if (scene || people) RebuildSidebar();
            if (!string.IsNullOrWhiteSpace(QueryParser.Parse(SearchText, _host.Search.People).Text))
                await RunSearchAsync(keepSelection: false);
        }
        catch (Exception e)
        {
            ModelText = "The AI models cannot start: " + e.Message;
        }
    }

    /// <summary>The same button stops a running download, so the command must run while it runs.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DownloadModel()
    {
        if (IsDownloadingModel)
        {
            _downloadCts?.Cancel();
            return;
        }
        _downloadCts = new CancellationTokenSource();
        IsDownloadingModel = true;
        try
        {
            var missing = ModelCatalog.All.Where(m => !_host.Models.IsInstalled(m)).ToList();
            var total = missing.Sum(m => m.TotalSize);
            long before = 0;
            foreach (var model in missing)
            {
                await _host.Models.DownloadAsync(model, new Progress<(long Done, long Total)>(p =>
                {
                    DownloadProgress = 100.0 * (before + p.Done) / total;
                    DownloadText = $"Downloading {model.Title}: {(before + p.Done) / 1048576} / {total / 1048576} MB";
                }), _downloadCts.Token);
                before += model.TotalSize;
            }
            await LoadModelAsync();
        }
        catch (OperationCanceledException)
        {
            DownloadText = "Download stopped; it continues where it ended next time.";
        }
        catch (Exception e)
        {
            DownloadText = "Download failed: " + e.Message;
        }
        finally
        {
            IsDownloadingModel = false;
        }
    }

    private FolderWatcher? _watcher;

    public void Dispose()
    {
        _watcher?.Dispose();
        _searchCts?.Cancel();
        _downloadCts?.Cancel();
    }
}
