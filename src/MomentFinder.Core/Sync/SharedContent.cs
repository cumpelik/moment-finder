using System.Text;
using Dapper;
using MomentFinder.Cloud;
using MomentFinder.Data;
using MomentFinder.Library;
using MomentFinder.People;
using MomentFinder.Vectors;

namespace MomentFinder.Sync;

/// <summary>
/// What is computed from a photo's content (its thumbnail, its search data, its people) is computed once for the whole library:
/// the computer that made it puts it into the cloud under the content's key, the others take it from there instead
/// of downloading the photo and computing it again. Stored once, however many computers use the library.
/// <code>
/// .medialens/shared/content/&lt;2 characters&gt;/&lt;quick hash&gt;-&lt;size&gt;.jpg     thumbnail
/// .medialens/shared/content/&lt;2 characters&gt;/&lt;quick hash&gt;-&lt;size&gt;.scene   search data (model, moments, vectors)
/// .medialens/shared/content/&lt;2 characters&gt;/&lt;quick hash&gt;-&lt;size&gt;[-r90].people  faces and figures (FoundPeople)
/// </code>
/// </summary>
public sealed class SharedContent
{
    private const int Batch = 500;
    /// <summary>Thumbnails are tens of kilobytes: the connections are what limits them, not the line.</summary>
    private const int SmallFilesAtOnce = 16;

    private readonly Database _db;
    private readonly CloudService _cloud;
    private readonly AppPaths _paths;
    private readonly Func<string?> _root;
    private readonly HashSet<long> _failed = [];

    public SharedContent(Database db, CloudService cloud, AppPaths paths, Func<string?> root)
    {
        _db = db;
        _cloud = cloud;
        _paths = paths;
        _root = root;
    }

    /// <summary>The search data, once its model is loaded.</summary>
    public FlatVectorIndex? Scene { get; set; }

    private string SceneField => $"scene:{Scene!.ModelId}:{Indexer.AnalysisVersion}";

    private static string Name(string quickHash, long size, string extension) => $"{quickHash[..2]}/{quickHash}-{size}{extension}";

    private sealed class Item
    {
        public long Id { get; init; }
        public string QuickHash { get; init; } = "";
        public long Size { get; init; }
        public int Rotation { get; init; }
    }

    // ---- taking ----

    /// <summary>Thumbnails and search data another computer made for photos still waiting for them here. True when some came.</summary>
    public async Task<bool> TakeAsync(CancellationToken ct)
    {
        if (_root() is not { } root) return false;
        var took = await TakeThumbnailsAsync(root, ct);
        if (Scene != null) took |= await TakeSceneAsync(root, ct);
        took |= await TakePeopleAsync(root, ct);
        return took;
    }

    /// <summary>A batch is about to be fetched; with how many photos still wait (to say how far the taking is).</summary>
    public Action<int>? Coming { get; set; }

    /// <summary>
    /// How many photos still wait for a thumbnail or search data another computer made. Not counted: those that did
    /// not come (they are made here).
    /// </summary>
    public int Left()
    {
        using var c = _db.Open();
        int Count(string field, string where) => c.ExecuteScalar<int>($"""
            SELECT COUNT(*) FROM media m
            WHERE m.missing=0 AND m.quick_hash IS NOT NULL AND {where}
              AND EXISTS(SELECT 1 FROM fact f WHERE f.obj='c:'||m.quick_hash||'-'||m.size AND f.field=@field AND f.value='1')
            """, new { field });
        var thumbs = Count("thumb", "m.thumb_state=0");
        var scene = Scene == null ? 0 : Count(SceneField, $"m.thumb_state IN (0,1) AND m.analysis_version<{Indexer.AnalysisVersion}");
        var people = c.ExecuteScalar<int>($"SELECT COUNT(*) FROM media m WHERE {PeopleWait}", new { peopleVersion = Indexer.PeopleVersion });
        return Math.Max(0, Math.Max(Math.Max(thumbs, scene) - _failed.Count, people - _peopleNotComing.Count));
    }

    /// <summary>
    /// Only what is marked good ("1"): "0" says the copy in the cloud was made wrong (a camcorder video's thumbnail from
    /// its squeezed picture) and is not taken; the first computer that makes it again gives it again.
    /// </summary>
    private List<Item> Waiting(string field, string where)
    {
        using var c = _db.Open();
        return c.Query<Item>($"""
            SELECT m.id AS Id, m.quick_hash AS QuickHash, m.size AS Size FROM media m
            JOIN fact f ON f.obj='c:'||m.quick_hash||'-'||m.size AND f.field=@field AND f.value='1'
            WHERE m.missing=0 AND m.quick_hash IS NOT NULL AND {where}
            LIMIT {Batch * 2}
            """, new { field }).Where(i => !_failed.Contains(i.Id)).Take(Batch).ToList();
    }

    private async Task<string?> DownloadAsync(string root, IEnumerable<string> names, CancellationToken ct)
    {
        var list = names.Distinct().ToList();
        if (list.Count == 0) return null;
        var staging = Path.Combine(_paths.CacheDir, "content-in-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            await _cloud.Rclone.CopyFilesAsync(CloudService.Join(root, "content"), staging, list, null, ct, SmallFilesAtOnce);
        }
        catch (RcloneException)
        {
            // What came is used; what did not is made here.
        }
        return staging;
    }

    private async Task<bool> TakeThumbnailsAsync(string root, CancellationToken ct)
    {
        var items = Waiting("thumb", "m.thumb_state=0");
        if (items.Count == 0) return false;
        Coming?.Invoke(Left());
        var staging = await DownloadAsync(root, items.Select(i => Name(i.QuickHash, i.Size, ".jpg")), ct);
        try
        {
            using var c = _db.Open();
            foreach (var i in items)
            {
                var file = Path.Combine(staging!, Name(i.QuickHash, i.Size, ".jpg"));
                if (!File.Exists(file))
                {
                    _failed.Add(i.Id);
                    continue;
                }
                var target = _paths.ThumbPath(i.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
                c.Execute("UPDATE media SET thumb_state=@ready WHERE id=@Id", new { ready = ThumbStates.Ready, i.Id });
            }
        }
        finally
        {
            if (staging != null) Directory.Delete(staging, true);
        }
        return true;
    }

    private async Task<bool> TakeSceneAsync(string root, CancellationToken ct)
    {
        var items = Waiting(SceneField, $"m.thumb_state=1 AND m.analysis_version<{Indexer.AnalysisVersion}");
        if (items.Count == 0) return false;
        Coming?.Invoke(Left());
        var staging = await DownloadAsync(root, items.Select(i => Name(i.QuickHash, i.Size, ".scene")), ct);
        try
        {
            foreach (var i in items)
            {
                var file = Path.Combine(staging!, Name(i.QuickHash, i.Size, ".scene"));
                var rows = File.Exists(file) ? ReadScene(file, i.Id) : null;
                if (rows == null)
                {
                    _failed.Add(i.Id);
                    continue;
                }
                Scene!.Put(i.Id, rows);
                using var c = _db.Open();
                c.Execute("UPDATE media SET analysis_version=@v WHERE id=@Id", new { v = Indexer.AnalysisVersion, i.Id });
            }
        }
        finally
        {
            if (staging != null) Directory.Delete(staging, true);
        }
        return true;
    }

    // ---- giving ----

    /// <summary>What this computer made for photos of shared folders and nobody gave yet: into the cloud. Returns how many.</summary>
    public async Task<int> GiveAsync(CancellationToken ct)
    {
        if (_root() is not { } root) return 0;
        var given = 0;
        // A few batches a round: the changes of the people are not held up behind thousands of thumbnails.
        for (var round = 0; round < 4; round++)
        {
            var n = await GiveThumbnailsAsync(root, ct);
            if (Scene != null) n += await GiveSceneAsync(root, ct);
            if (n == 0) break;
            given += n;
        }
        return given + await GivePeopleAsync(root, ct);
    }

    private List<Item> NotGiven(string field, string where)
    {
        using var c = _db.Open();
        return c.Query<Item>($"""
            SELECT m.id AS Id, m.quick_hash AS QuickHash, m.size AS Size FROM media m JOIN source s ON s.id=m.source_id
            WHERE m.missing=0 AND m.quick_hash IS NOT NULL AND {where}
              AND EXISTS(SELECT 1 FROM fact d WHERE d.obj='f:'||s.uid AND d.field='def')
              AND NOT EXISTS(SELECT 1 FROM fact d WHERE d.obj='f:'||s.uid AND d.field='deleted' AND d.value='1')
              AND NOT EXISTS(SELECT 1 FROM fact f WHERE f.obj='c:'||m.quick_hash||'-'||m.size AND f.field=@field AND f.value='1')
            LIMIT {Batch}
            """, new { field }).ToList();
    }

    private async Task<int> UploadAsync(string root, string field, List<(Item Item, Action<string> Write)> files, string extension, CancellationToken ct)
    {
        if (files.Count == 0) return 0;
        var staging = Path.Combine(_paths.CacheDir, "content-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            var names = new List<string>();
            foreach (var (item, write) in files)
            {
                var name = Name(item.QuickHash, item.Size, extension);
                var path = Path.Combine(staging, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                write(path);
                names.Add(name);
            }
            await _cloud.Rclone.CopyFilesAsync(staging, CloudService.Join(root, "content"), names, null, ct, SmallFilesAtOnce);
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            foreach (var (item, _) in files) _db.Facts.Set(c, tx, Keys.Content(item.QuickHash, item.Size), field, "1");
            tx.Commit();
            return files.Count;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    private Task<int> GiveThumbnailsAsync(string root, CancellationToken ct)
    {
        var files = NotGiven("thumb", $"m.thumb_state={ThumbStates.Ready}")
            .Where(i => File.Exists(_paths.ThumbPath(i.Id)))
            .Select(i => (i, (Action<string>)(path => File.Copy(_paths.ThumbPath(i.Id), path, true)))).ToList();
        return UploadAsync(root, "thumb", files, ".jpg", ct);
    }

    private Task<int> GiveSceneAsync(string root, CancellationToken ct)
    {
        var files = new List<(Item, Action<string>)>();
        foreach (var i in NotGiven(SceneField, $"m.analysis_version>={Indexer.AnalysisVersion}"))
        {
            var rows = Scene!.RowsOf(i.Id);
            if (rows.Count > 0) files.Add((i, path => WriteScene(path, Scene.ModelId, rows)));
        }
        return UploadAsync(root, SceneField, files, ".scene", ct);
    }

    // ---- people ----

    private const int PeopleBatch = 200;

    /// <summary>
    /// How long a round gives people: finding them took days, so a computer that shares them for the first time has
    /// thousands of files to send, and the changes of the others are not to wait for all of them.
    /// </summary>
    private static readonly TimeSpan PeopleRound = TimeSpan.FromSeconds(40);

    /// <summary>In the cloud, waiting to be taken here. One whose analysis failed here takes another computer's.</summary>
    private const string PeopleWait =
        "m.missing=0 AND m.quick_hash IS NOT NULL AND m.thumb_state=1 AND (m.people_version<@peopleVersion OR m.people_failed=1) AND " + SharedPeople.Given;

    /// <summary>Said to be in the cloud, but the file was not there or was damaged: not asked for again until the next start.</summary>
    private readonly HashSet<long> _peopleNotComing = [];
    /// <summary>Analyzed on another computer (this library was copied from it): their pictures are there, so it is the one to give them.</summary>
    private readonly HashSet<long> _peopleWithoutCrops = [];
    private DateTime _peopleAgainAt;

    /// <summary>The storage did not answer while people were being taken: they are asked for again, never looked for here instead.</summary>
    public bool Interrupted { get; private set; }

    /// <summary>The people of these photos and videos came from another computer. Raised on a background thread.</summary>
    public event Action<IReadOnlyList<long>>? PeopleTaken;

    private static string PeopleName(Item i) => Name(i.QuickHash, i.Size, (i.Rotation == 0 ? "" : $"-r{i.Rotation}") + ".people");

    /// <summary>How long a storage that did not answer is left alone.</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromMinutes(1);

    private async Task<bool> TakePeopleAsync(string root, CancellationToken ct)
    {
        if (DateTime.UtcNow < _peopleAgainAt) return false;
        List<Item> items;
        using (var c = _db.Open())
            items = c.Query<Item>($"""
                SELECT m.id AS Id, m.quick_hash AS QuickHash, m.size AS Size, m.rotation AS Rotation FROM media m
                WHERE {PeopleWait} ORDER BY m.rotation<>0 DESC, m.taken_at DESC LIMIT @limit
                """, new { peopleVersion = Indexer.PeopleVersion, limit = PeopleBatch + _peopleNotComing.Count })
                .Where(i => !_peopleNotComing.Contains(i.Id)).Take(PeopleBatch).ToList();
        Interrupted = false;
        if (items.Count == 0) return false;
        Coming?.Invoke(Left());
        var staging = Path.Combine(_paths.CacheDir, "content-in-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var taken = new List<long>();
        try
        {
            try
            {
                await _cloud.Rclone.CopyFilesAsync(CloudService.Join(root, "content"), staging, items.Select(PeopleName).Distinct().ToList(), null, ct, SmallFilesAtOnce);
            }
            catch (RcloneException)
            {
                Interrupted = true;
                _peopleAgainAt = DateTime.UtcNow + RetryAfter;
            }
            var people = new PeopleRepository(_db);
            foreach (var i in items)
            {
                ct.ThrowIfCancellationRequested();
                var file = Path.Combine(staging, PeopleName(i));
                if (File.Exists(file) && FoundPeople.Read(file) is { } found)
                {
                    SavePeople(people, i, found);
                    taken.Add(i.Id);
                }
                else if (!Interrupted)
                {
                    // Said to be wrong: a computer that has them gives them again; without one they are looked for.
                    _peopleNotComing.Add(i.Id);
                    using var c = _db.Open();
                    _db.Facts.Set(c, null, Keys.Content(i.QuickHash, i.Size), SharedPeople.Field(Indexer.PeopleVersion, i.Rotation), "0");
                }
            }
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            if (taken.Count > 0) PeopleTaken?.Invoke(taken);
        }
        return taken.Count > 0;
    }

    /// <summary>As if they were found here: what the people of the library said of them (who it is, who it is not) is put on them.</summary>
    private void SavePeople(PeopleRepository people, Item i, FoundPeople found)
    {
        var ids = people.ReplaceDetections(i.Id, found.Detections, found.Paths);
        for (var n = 0; n < ids.Count; n++)
        {
            if (found.Crops[n] is not { } crop) continue;
            var path = _paths.PeopleCropPath(ids[n]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, crop);
        }
        using var c = _db.Open();
        // Turned by the user meanwhile: these are of the picture as it was, the people are looked for again.
        c.Execute("UPDATE media SET people_version=@v, people_failed=0 WHERE id=@Id AND rotation=@Rotation",
            new { v = Indexer.PeopleVersion, i.Id, i.Rotation });
    }

    /// <summary>What this computer found and nobody gave yet, the newest photos first.</summary>
    private List<Item> PeopleToGive()
    {
        using var c = _db.Open();
        return c.Query<Item>($"""
            SELECT m.id AS Id, m.quick_hash AS QuickHash, m.size AS Size, m.rotation AS Rotation FROM media m
            WHERE m.missing=0 AND m.quick_hash IS NOT NULL AND m.people_version>=@peopleVersion AND m.people_failed=0
              AND {SharedPeople.SharedFolder} AND NOT {SharedPeople.Given}
            ORDER BY m.taken_at DESC
            """, new { peopleVersion = Indexer.PeopleVersion })
            .Where(i => !_peopleWithoutCrops.Contains(i.Id)).DistinctBy(PeopleName).ToList();
    }

    private async Task<int> GivePeopleAsync(string root, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var waiting = new List<Item>();
        foreach (var i in PeopleToGive())
            if (HasCrops(i.Id)) waiting.Add(i);
            else _peopleWithoutCrops.Add(i.Id);
        // Too many for one go: the others learn at once that they are here, and do not look for them meanwhile.
        if (waiting.Count > PeopleBatch) SayReady(waiting);
        var given = 0;
        foreach (var batch in waiting.Chunk(PeopleBatch))
        {
            if (given > 0 && started.Elapsed > PeopleRound) break;
            var staging = Path.Combine(_paths.CacheDir, "content-out-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var i in batch)
                {
                    var path = Path.Combine(staging, PeopleName(i));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    ReadPeople(i.Id).Write(path);
                }
                await _cloud.Rclone.CopyFilesAsync(staging, CloudService.Join(root, "content"), batch.Select(PeopleName).ToList(), null, ct, SmallFilesAtOnce);
                using var c = _db.Open();
                using var tx = c.BeginTransaction();
                foreach (var i in batch)
                {
                    _db.Facts.Set(c, tx, Keys.Content(i.QuickHash, i.Size), SharedPeople.Field(Indexer.PeopleVersion, i.Rotation), "1");
                    // The same file may be in more folders: who was confirmed is said of each of them.
                    foreach (var id in c.Query<long>("SELECT id FROM media WHERE quick_hash=@QuickHash AND size=@Size", i, tx).ToList())
                        FactApplier.SayCarried(c, tx, _db.Facts, id);
                }
                tx.Commit();
                given += batch.Length;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }
        return given;
    }

    private void SayReady(List<Item> waiting)
    {
        using var c = _db.Open();
        var unsaid = c.Query<long>($"""
            SELECT m.id FROM media m WHERE m.quick_hash IS NOT NULL AND m.people_version>=@peopleVersion AND NOT {SharedPeople.ReadySomewhere}
            """, new { peopleVersion = Indexer.PeopleVersion, soon = SharedPeople.Time(DateTimeOffset.UtcNow + SharedPeople.Ready / 2) }).ToHashSet();
        using var tx = c.BeginTransaction();
        var value = SharedPeople.By(SharedPeople.Ready, _db.Device.Id);
        foreach (var i in waiting.Where(i => unsaid.Contains(i.Id)))
            _db.Facts.Set(c, tx, Keys.Content(i.QuickHash, i.Size), SharedPeople.ByField(Indexer.PeopleVersion, i.Rotation), value);
        tx.Commit();
    }

    /// <summary>The faces and figures have their small pictures here, at least most of them.</summary>
    private bool HasCrops(long mediaId)
    {
        using var c = _db.Open();
        var ids = c.Query<long>("SELECT id FROM detection WHERE media_id=@mediaId", new { mediaId }).ToList();
        return ids.Count(id => !File.Exists(_paths.PeopleCropPath(id))) * 2 <= ids.Count;
    }

    private FoundPeople ReadPeople(long mediaId)
    {
        var (detections, paths, ids) = new PeopleRepository(_db).FoundIn(mediaId);
        return new FoundPeople(detections, paths, ids.Select(id =>
        {
            try
            {
                return File.ReadAllBytes(_paths.PeopleCropPath(id));
            }
            catch (IOException)
            {
                return null;
            }
        }).ToList());
    }

    /// <summary>This computer is about to look for the people of these: the others leave them to it.</summary>
    public void Claim(IEnumerable<MediaItem> items) => SayBy(items, SharedPeople.By(SharedPeople.Working, _db.Device.Id));

    /// <summary>Paused or stopped before their turn: anybody may look for them.</summary>
    public void Release(IEnumerable<MediaItem> items) => SayBy(items, null);

    private void SayBy(IEnumerable<MediaItem> items, string? value)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var i in items)
        {
            if (i.QuickHash == null || c.ExecuteScalar<long>($"SELECT COUNT(*) FROM media m WHERE m.id=@Id AND {SharedPeople.SharedFolder}", new { i.Id }, tx) == 0) continue;
            _db.Facts.Set(c, tx, Keys.Content(i.QuickHash, i.Size), SharedPeople.ByField(Indexer.PeopleVersion, i.Rotation), value);
        }
        tx.Commit();
    }

    // ---- the search data file ----

    private static readonly byte[] Magic = "MFS1"u8.ToArray();

    private static void WriteScene(string path, string modelId, IReadOnlyList<VectorRow> rows)
    {
        using var w = new BinaryWriter(File.Create(path), Encoding.UTF8);
        w.Write(Magic);
        w.Write(modelId);
        w.Write(rows[0].Vector.Length);
        w.Write(rows.Count);
        foreach (var r in rows)
        {
            w.Write(r.TimeMs);
            foreach (var v in r.Vector) w.Write((Half)v);
        }
    }

    /// <summary>The rows of a search data file; null when it is another model's or damaged.</summary>
    private List<VectorRow>? ReadScene(string path, long mediaId)
    {
        try
        {
            using var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual(Magic) || r.ReadString() != Scene!.ModelId) return null;
            var dims = r.ReadInt32();
            if (dims != Scene.Dimension) return null;
            var count = r.ReadInt32();
            var rows = new List<VectorRow>(count);
            for (var i = 0; i < count; i++)
            {
                var time = r.ReadInt32();
                var vector = new float[dims];
                for (var d = 0; d < dims; d++) vector[d] = (float)r.ReadHalf();
                rows.Add(new VectorRow(mediaId, time, vector));
            }
            return rows;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }
}
