using Dapper;
using MomentFinder.Analysis;
using MomentFinder.Analysis.Siglip;
using MomentFinder.Analysis.Translation;
using MomentFinder.Buckets;
using MomentFinder.Cloud;
using MomentFinder.Data;
using MomentFinder.Analysis.People;
using MomentFinder.Library;
using MomentFinder.People;
using MomentFinder.Search;
using MomentFinder.Vectors;

namespace MomentFinder;

/// <summary>All services of one library, shared by the application and the command line.</summary>
public sealed class LibraryHost : IDisposable
{
    public AppPaths Paths { get; }
    public Database Db { get; }
    public MediaRepository Repo { get; }
    public BucketService Buckets { get; }
    public SearchService Search { get; }
    public Indexer Indexer { get; }
    /// <summary>Folders of the cloud prepared for watching (brought here before they are played).</summary>
    public PreparedFolders Prepared { get; }
    public ModelManager Models { get; }
    public PeopleRepository People { get; }
    public IdentityService Identity { get; }
    public EventBuilder Events { get; }
    public CloudService Cloud { get; }
    public MirrorScheduler Mirrors { get; }
    /// <summary>What the user asked to be done in the folders in the cloud: uploads, moves, deletes.</summary>
    public CloudJobs Jobs { get; }
    /// <summary>The views of 360 videos that follow people: made once for the show and for the movies.</summary>
    public MomentFinder.Memories.Views360 Views360 { get; }
    /// <summary>The movies the user asked to be made of the shots of Memories.</summary>
    public MomentFinder.Memories.MovieJobs Movies { get; }
    /// <summary>The library shared with the other computers that use it: changes go out and come in.</summary>
    public MomentFinder.Sync.LibrarySync Sync { get; }
    /// <summary>What the background work did (the history of What is going on).</summary>
    public ActivityLog Activity { get; }
    /// <summary>Copying the library of another computer here (put in place at the next start).</summary>
    public LibraryRestore Restore { get; }
    public PeopleModel? PeopleModel { get; private set; }

    public SiglipModel? SceneModel { get; private set; }
    /// <summary>Place names for GPS positions, once downloaded.</summary>
    public MomentFinder.Places.PlaceNames? Places { get; private set; }

    public bool TryLoadPlaces()
    {
        if (Places != null) return true;
        if (!Models.IsInstalled(ModelCatalog.Places)) return false;
        Places = new MomentFinder.Places.PlaceNames(Path.Combine(Models.DirOf(ModelCatalog.Places), "cities1000.zip"));
        return true;
    }
    public FlatVectorIndex? SceneIndex { get; private set; }
    public MarianTranslator? Translator { get; private set; }

    public LibraryHost(AppPaths? paths = null)
    {
        Paths = paths ?? new AppPaths();
        // A library downloaded with a recovery string takes its place before anything opens the old one.
        LibraryRestore.ApplyPending(Paths);
        Db = new Database(Paths.DbPath);
        LibraryRestore.AdaptToThisComputer(Paths, Db);
        Restore = new LibraryRestore(Paths);
        Repo = new MediaRepository(Db);
        Buckets = new BucketService(Db, Repo);
        Search = new SearchService(Repo);
        Cloud = new CloudService(Paths, Db, Repo);
        Indexer = new Indexer(Paths, Repo, Cloud.Rclone) { VideoStream = Cloud.Streams.UrlAsync };
        Mirrors = new MirrorScheduler(Cloud, Db);
        Jobs = new CloudJobs(Paths, Db, Repo, Cloud);
        Jobs.LibraryChanged += Indexer.Wake;
        Jobs.ScanWanted += Indexer.RequestScan;
        Indexer.Busy = Jobs.IsBusy;
        Prepared = new PreparedFolders(Db, Repo);
        Indexer.Prepared = Prepared;
        Prepared.Changed += Indexer.PreparedChanged;
        Sync = new MomentFinder.Sync.LibrarySync(Db, Cloud, Paths);
        Db.Facts.Recorded += Sync.Wake;
        Indexer.SharedContentBatch = Sync.Content.TakeAsync;
        Sync.Content.Coming = Indexer.SharedContentComing;
        Indexer.SharedLeft = () => Sync.Enabled ? Sync.Content.Left() : 0;
        Sync.Content.PeopleTaken += Indexer.PeopleCame;
        Sync.Reachable += Indexer.Wake;
        Indexer.SharedAs = () => Sync.Enabled ? Db.Device.Id : null;
        Indexer.PeopleClaim = (items, claim) =>
        {
            if (!Sync.Enabled) return;
            if (claim) Sync.Content.Claim(items);
            else Sync.Content.Release(items);
        };
        // At most a minute: offline, the library is worked on with what is here.
        Indexer.BeforeWork = ct => Sync.FirstRound.WaitAsync(TimeSpan.FromSeconds(60), ct);
        Activity = new ActivityLog(Db);
        Indexer.Log = Mirrors.Log = Jobs.Log = Sync.Log = Activity;
        People = new PeopleRepository(Db);
        Views360 = new MomentFinder.Memories.Views360(People, Path.Combine(Paths.CacheDir, "views360")) { Streams = Cloud.Streams };
        Movies = new MomentFinder.Memories.MovieJobs(Paths, Db, new MomentFinder.Memories.MovieRenderer(Repo, People)
        {
            VideoStream = Cloud.Streams.UrlAsync,
            Views = Views360,
        })
        {
            Log = Activity,
        };
        Models = new ModelManager(Paths.ModelDir);
        Identity = new IdentityService(People);
        Events = new EventBuilder(Db);
        Search.FirstAppearance = ids => People.FirstAppearance(ids);
        RefreshNames();
    }

    /// <summary>The search box learns new and renamed people.</summary>
    public void RefreshNames() =>
        Search.People = People.ListPersons().Select(p => new NamedPerson(p.Id, p.Name)).ToList();

    public bool PeopleModelInstalled => ModelCatalog.PeopleModels.All(Models.IsInstalled);

    /// <summary>Loads face and person recognition when downloaded.</summary>
    public bool TryLoadPeopleModel()
    {
        if (PeopleModel != null) return true;
        if (!PeopleModelInstalled) return false;
        PeopleModel = new PeopleModel(Models.DirOf(ModelCatalog.Faces), Models.DirOf(ModelCatalog.Persons), Models.DirOf(ModelCatalog.Reid));
        Indexer.AttachPeople(new PeopleAnalyzer(Paths, People, PeopleModel), Identity, Events);
        return true;
    }

    public bool SceneModelInstalled => Models.IsInstalled(ModelCatalog.Siglip2Base);

    /// <summary>Loads the search model when it is downloaded; until then the library works without text search.</summary>
    public bool TryLoadSceneModel()
    {
        if (Translator == null && Models.IsInstalled(ModelCatalog.CzechToEnglish))
        {
            Translator = new MarianTranslator(Models.DirOf(ModelCatalog.CzechToEnglish));
            Search.Translate = Translator.Translate;
        }
        if (SceneModel != null) return true;
        if (!SceneModelInstalled) return false;
        var model = new SiglipModel(Models.DirOf(ModelCatalog.Siglip2Base));
        var index = new FlatVectorIndex(Db, Path.Combine(Paths.VectorDir, "scene.vec"), model.ModelId, model.Dimension,
            onReset: () =>
            {
                using var c = Db.Open();
                c.Execute("UPDATE media SET analysis_version=0");
            });
        SceneModel = model;
        SceneIndex = index;
        Sync.Content.Scene = index;
        Search.AttachSceneModel(model, index);
        Indexer.AttachSceneModel(model, index);
        return true;
    }

    public void Dispose()
    {
        Db.FlushSettings();
        Indexer.Dispose();
        Mirrors.Dispose();
        Jobs.Dispose();
        Movies.Dispose();
        Sync.Dispose();
        Cloud.Streams.Dispose();
        SceneIndex?.Dispose();
        SceneModel?.Dispose();
        Translator?.Dispose();
        PeopleModel?.Dispose();
    }
}
