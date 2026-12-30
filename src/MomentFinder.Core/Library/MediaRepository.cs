using System.Text;
using Dapper;
using MomentFinder.Data;
using MomentFinder.Sync;

namespace MomentFinder.Library;

public sealed record MediaFilter
{
    public long? SourceId { get; init; }
    /// <summary>With SourceId: only this folder of the source and the folders in it ("a/b", no slash at the ends).</summary>
    public string? Folder { get; init; }
    /// <summary>Any of these folders (each with the folders in it): several chosen together.</summary>
    public IReadOnlyList<FolderRef> Folders { get; init; } = [];
    public MediaKind? Kind { get; init; }
    /// <summary>Inclusive, TakenAt milliseconds.</summary>
    public long? From { get; init; }
    /// <summary>Exclusive, TakenAt milliseconds.</summary>
    public long? To { get; init; }
    /// <summary>Any of these spans (from inclusive, to exclusive, TakenAt milliseconds): several months or years.</summary>
    public IReadOnlyList<(long From, long To)> Spans { get; init; } = [];
    public long? BucketId { get; init; }
    /// <summary>All of these people are on the item.</summary>
    public IReadOnlyList<long> PersonIds { get; init; } = [];
    /// <summary>Any of these people is on the item.</summary>
    public IReadOnlyList<long> AnyPersonIds { get; init; } = [];
    /// <summary>Only these items.</summary>
    public IReadOnlyCollection<long>? Ids { get; init; }
    /// <summary>Videos with moments worth watching (InterestingMoments), the best first, each from its best moment.</summary>
    public bool BestMoments { get; init; }
}

/// <summary>A folder of a source ("a/b", no slash at the ends; empty: the whole source).</summary>
public sealed record FolderRef(long SourceId, string Folder);

/// <summary>What the scanner found on disk for one file.</summary>
public sealed record ScannedFile(
    string RelPath, MediaKind Kind, long Size, long Mtime, string? QuickHash, long TakenAt,
    int? Width, int? Height, long? DurationMs, double? Lat, double? Lon, string? Camera, bool? TakenFromFile = null);

public sealed record KnownFile(long Id, string RelPath, long Size, long Mtime, long Missing, long Listed)
{
    public bool IsMissing => Missing != 0;
    /// <summary>Known only from the cloud's listing: not read yet.</summary>
    public bool IsListed => Listed != 0;
}

public sealed class MediaRepository
{
    private readonly Database _db;

    static MediaRepository() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    public MediaRepository(Database db)
    {
        _db = db;
        ReadOnly = new ReadOnlyLock(db);
    }

    /// <summary>Which sources are read-only now.</summary>
    public ReadOnlyLock ReadOnly { get; }

    public Database Db => _db;

    private const string MediaColumns =
        "m.id, m.source_id, m.rel_path, m.kind, m.size, m.mtime, m.quick_hash, m.taken_at, m.width, m.height, " +
        "m.duration_ms, m.lat, m.lon, m.camera, m.thumb_state, m.analysis_version, m.rotation";

    // ---- sources ----

    public Source AddSource(string kind, string root, string name, string? remote = null)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var id = c.ExecuteScalar<long>(
            "INSERT INTO source(kind,root,name,added_at,remote,uid) VALUES(@kind,@root,@name,@now,@remote,@uid) RETURNING id",
            new { kind, root, name, now, remote, uid = Keys.NewUid() }, tx);
        // A folder in the cloud is everybody's: it shows on every computer of the library.
        SharedFolders.Publish(c, tx, _db.Facts, _db.Device, id);
        tx.Commit();
        return new Source { Id = id, Kind = kind, Root = root, Name = name, AddedAt = now, Remote = remote };
    }

    public void SetSourceRoot(long id, string root)
    {
        using var c = _db.Open();
        c.Execute("UPDATE source SET root=@root WHERE id=@id", new { id, root });
    }

    public List<Source> ListSources()
    {
        using var c = _db.Open();
        return c.Query<Source>("SELECT * FROM source ORDER BY name COLLATE NOCASE").ToList();
    }

    /// <summary>How many photos and videos each folder has right in it (not in its folders), per source: the folders on the left.</summary>
    public List<FolderCount> FolderCounts()
    {
        using var c = _db.Open();
        // rtrim(path, path without its slashes) leaves the path up to its last slash: the folder the file is in.
        return c.Query<FolderCount>("""
            SELECT source_id AS SourceId, rtrim(rel_path, replace(rel_path, '/', '')) AS Folder, COUNT(*) AS Count
            FROM media WHERE missing=0 GROUP BY source_id, Folder
            """).ToList();
    }

    public Dictionary<long, long> CountBySource()
    {
        using var c = _db.Open();
        return c.Query<(long SourceId, long Count)>("SELECT source_id, COUNT(*) FROM media WHERE missing=0 GROUP BY source_id")
            .ToDictionary(r => r.SourceId, r => r.Count);
    }

    public void RemoveSource(long id)
    {
        ReadOnly.ThrowIfLocked(id);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        // Removed from the library here: from every computer's (the files stay where they are).
        SharedFolders.Removed(c, tx, _db.Facts, c.ExecuteScalar<string?>("SELECT uid FROM source WHERE id=@id", new { id }, tx));
        c.Execute("DELETE FROM source WHERE id=@id", new { id }, tx);
        tx.Commit();
    }

    /// <summary>What the folder's marker in the cloud says: the backup of another computer's folder is only for looking.</summary>
    public void SetCloudRole(long sourceId, bool readOnly, string? homeName)
    {
        using var c = _db.Open();
        c.Execute("UPDATE source SET read_only=@readOnly, home_name=@homeName WHERE id=@sourceId", new { sourceId, readOnly, homeName });
    }

    public void SetLastScan(long sourceId, long at)
    {
        using var c = _db.Open();
        c.Execute("UPDATE source SET last_scan_at=@at WHERE id=@sourceId", new { sourceId, at });
    }

    // ---- scanning ----

    public Dictionary<string, KnownFile> KnownFiles(long sourceId)
    {
        using var c = _db.Open();
        return c.Query<KnownFile>("SELECT id, rel_path, size, mtime, missing, listed FROM media WHERE source_id=@sourceId",
                new { sourceId })
            .ToDictionary(f => f.RelPath, StringComparer.Ordinal);
    }

    /// <summary>
    /// Files of a folder in the cloud known only from its listing: in the library at once (the folders, the names,
    /// the date their path says), read later. A place that has a row already keeps it.
    /// </summary>
    public void AddListed(long sourceId, IReadOnlyCollection<ScannedFile> files)
    {
        if (files.Count == 0) return;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var f in files)
        {
            c.Execute("""
                INSERT INTO media(source_id, rel_path, kind, size, mtime, taken_at, taken_from_file, listed)
                VALUES(@sourceId, @RelPath, @Kind, @Size, @Mtime, @TakenAt, @TakenFromFile, 1)
                ON CONFLICT(source_id, rel_path) DO NOTHING
                """, new { sourceId, f.RelPath, Kind = (int)f.Kind, f.Size, f.Mtime, f.TakenAt, f.TakenFromFile }, tx);
        }
        tx.Commit();
    }

    /// <summary>Rows only listed, never read (their files are gone from the cloud, or another row takes their place).</summary>
    public void DeleteListed(long sourceId, IEnumerable<string> relPaths)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var relPath in relPaths)
            c.Execute("DELETE FROM media WHERE source_id=@sourceId AND rel_path=@relPath AND listed=1", new { sourceId, relPath }, tx);
        tx.Commit();
    }

    /// <summary>
    /// Inserts new files and updates changed ones; a changed file gets a new thumbnail and a new analysis. A photo
    /// that was only listed keeps the thumbnail the grid made for it meanwhile (the same file); a video gets its
    /// usual frame, now that its length is known.
    /// </summary>
    public void Upsert(long sourceId, IReadOnlyCollection<ScannedFile> files)
    {
        if (files.Count == 0) return;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var f in files)
        {
            c.Execute("""
                INSERT INTO media(source_id, rel_path, kind, size, mtime, quick_hash, taken_at, width, height,
                                  duration_ms, lat, lon, camera, taken_from_file)
                VALUES(@sourceId, @RelPath, @Kind, @Size, @Mtime, @QuickHash, @TakenAt, @Width, @Height,
                       @DurationMs, @Lat, @Lon, @Camera, @TakenFromFile)
                ON CONFLICT(source_id, rel_path) DO UPDATE SET
                    kind=excluded.kind, size=excluded.size, mtime=excluded.mtime, quick_hash=excluded.quick_hash,
                    taken_at=excluded.taken_at, width=excluded.width, height=excluded.height,
                    duration_ms=excluded.duration_ms, lat=excluded.lat, lon=excluded.lon, camera=excluded.camera,
                    taken_from_file=excluded.taken_from_file,
                    thumb_state=CASE WHEN listed=1 AND size=excluded.size AND excluded.kind=@photo THEN thumb_state ELSE 0 END,
                    people_version=CASE WHEN size<>excluded.size OR quick_hash<>excluded.quick_hash THEN 0 ELSE people_version END,
                    analysis_version=0, missing=0, listed=0
                """,
                new
                {
                    sourceId, f.RelPath, Kind = (int)f.Kind, f.Size, f.Mtime, f.QuickHash, f.TakenAt, f.Width, f.Height,
                    f.DurationMs, f.Lat, f.Lon, f.Camera, f.TakenFromFile, photo = (int)MediaKind.Photo,
                }, tx);
        }
        tx.Commit();
    }

    /// <summary>
    /// Photos and videos without a date of their own take the date their folders or file name say (Media.PathDate),
    /// when the file's time is not in it: read before that was done, or said by a computer that does not do it yet.
    /// The same on every computer of a shared library (the path decides). Returns how many were dated.
    /// </summary>
    public int DateByFolderNames()
    {
        using var c = _db.Open();
        var dated = c.Query<(long Id, string RelPath, long TakenAt, long Mtime, bool? FromFile, int Kind, bool HasCamera, bool InCloud)>("""
                SELECT m.id, m.rel_path, m.taken_at, m.mtime, m.taken_from_file, m.kind, m.camera IS NOT NULL, s.kind='cloud'
                FROM media m JOIN source s ON s.id=m.source_id WHERE m.taken_from_file IS NULL OR m.taken_from_file=1
                """)
            .Where(m => Media.MediaProbe.Undated(m.FromFile, m.TakenAt, m.Mtime, m.InCloud, m.Kind == (int)MediaKind.Photo, m.HasCamera))
            .Select(m => (m.Id, TakenAt: Media.PathDate.TakenAt(m.RelPath, m.TakenAt)))
            .Where(m => m.TakenAt != null).ToList();
        if (dated.Count == 0) return 0;
        using var tx = c.BeginTransaction();
        foreach (var (id, takenAt) in dated)
            c.Execute("UPDATE media SET taken_at=@takenAt, taken_from_file=1 WHERE id=@id", new { id, takenAt }, tx);
        tx.Commit();
        return dated.Count;
    }

    /// <summary>Of these photos and videos, the ones without a date of their own (dated by their file, folder or file name).</summary>
    public HashSet<long> Undated(IReadOnlyCollection<long> mediaIds)
    {
        if (mediaIds.Count == 0) return [];
        using var c = _db.Open();
        return c.Query<long>("SELECT id FROM media WHERE taken_from_file=1 AND id IN @mediaIds", new { mediaIds }).ToHashSet();
    }

    /// <summary>A row with the same content as a scanned file, and where it is (was).</summary>
    public sealed class SameFile
    {
        public long Id { get; init; }
        public long SourceId { get; init; }
        public string RelPath { get; init; } = "";
        public bool Missing { get; init; }
        public string Kind { get; init; } = "";
        public string Root { get; init; } = "";
    }

    public List<SameFile> SameContent(string quickHash, long size)
    {
        using var c = _db.Open();
        return c.Query<SameFile>("""
            SELECT m.id, m.source_id, m.rel_path, m.missing, s.kind, s.root
            FROM media m JOIN source s ON s.id=m.source_id
            WHERE m.quick_hash=@quickHash AND m.size=@size ORDER BY m.id
            """, new { quickHash, size }).ToList();
    }

    /// <summary>The file is at another place now: the row follows, with all that hangs on its id.</summary>
    public void Move(long id, long sourceId, string relPath, long mtime)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var before = c.ExecuteScalar<string?>("SELECT uid FROM media WHERE id=@id", new { id }, tx);
        c.Execute("UPDATE media SET source_id=@sourceId, rel_path=@relPath, mtime=@mtime, missing=0 WHERE id=@id",
            new { id, sourceId, relPath, mtime }, tx);
        // Its key is made of its place: what anybody said of it under the old key follows it.
        var after = c.ExecuteScalar<string?>("SELECT uid FROM media WHERE id=@id", new { id }, tx);
        if (before != null && after != null && before != after)
        {
            // In a folder that lives in the cloud the others learn its new place first, then that it is the same photo.
            Catalog.Say(_db, c, tx, id);
            _db.Facts.Set(c, tx, Keys.Media(before), "moved", after);
            // Said to be at the old place: it is not there any more (the others would keep a photo nobody can open).
            if (FactStore.Get(c, tx, Keys.Media(before), "file") != null && FactStore.Get(c, tx, Keys.Media(before), "gone") != "1")
                _db.Facts.Set(c, tx, Keys.Media(before), "gone", "1");
        }
        tx.Commit();
    }

    /// <summary>
    /// A file moved inside the cloud by this computer: its row follows. A row left at the new place from before (a
    /// file that was there once) makes way: the cloud was looked at, nothing is there now but this file.
    /// </summary>
    public void MoveInCloud(long id, long sourceId, string relPath)
    {
        using (var c = _db.Open())
            c.Execute("DELETE FROM media WHERE source_id=@sourceId AND rel_path=@relPath AND id<>@id", new { sourceId, relPath, id });
        long mtime;
        using (var c = _db.Open()) mtime = c.ExecuteScalar<long>("SELECT mtime FROM media WHERE id=@id", new { id });
        Move(id, sourceId, relPath, mtime);
    }

    /// <summary>The rows of these places of a source (missing ones too), by their path.</summary>
    public Dictionary<string, long> IdsOf(long sourceId, IEnumerable<string> relPaths)
    {
        using var c = _db.Open();
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var chunk in relPaths.Distinct().Chunk(500))
            foreach (var (path, id) in c.Query<(string, long)>("SELECT rel_path, id FROM media WHERE source_id=@sourceId AND rel_path IN @chunk",
                         new { sourceId, chunk }))
                ids[path] = id;
        return ids;
    }

    /// <summary>The folders of a source that hold photos or videos, each with those above it ("2024", "2024/Ski").</summary>
    public List<string> Folders(long sourceId)
    {
        using var c = _db.Open();
        // The path up to its last slash: what is left when the name's own letters are cut from the end.
        var folders = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dir in c.Query<string>(
                     "SELECT DISTINCT rtrim(rel_path, replace(rel_path, '/', '')) FROM media WHERE source_id=@sourceId AND missing=0", new { sourceId }))
        {
            var folder = dir.TrimEnd('/');
            while (folder.Length > 0 && folders.Add(folder))
                folder = folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "";
        }
        return folders.ToList();
    }

    /// <summary>A file uploaded from this computer: read from where it came from while it is there, not downloaded again.</summary>
    public void SetUploadOrigin(long mediaId, string path)
    {
        using var c = _db.Open();
        c.Execute("INSERT INTO upload_origin(media_id, path) VALUES(@mediaId, @path) ON CONFLICT(media_id) DO UPDATE SET path=excluded.path",
            new { mediaId, path });
    }

    public void SetMissing(IEnumerable<long> ids, bool missing)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var id in ids)
            c.Execute("UPDATE media SET missing=@missing WHERE id=@id", new { id, missing }, tx);
        tx.Commit();
    }

    // ---- queries ----

    /// <summary>The same file (quick hash and size) in a folder on this computer, if it is there now.</summary>
    public string? LocalTwinPath(MediaItem item)
    {
        using var c = _db.Open();
        // Uploaded from this computer, and still where it was (the same size and time): that very file.
        if (c.ExecuteScalar<string?>("SELECT path FROM upload_origin WHERE media_id=@Id", new { item.Id }) is { } origin)
        {
            try
            {
                if (new FileInfo(origin) is { Exists: true } f && f.Length == item.Size &&
                    Math.Abs(new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds() - item.Mtime) <= 1000)
                    return origin;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A disk that is away, a path this system cannot have: downloaded like any other.
            }
        }
        if (item.QuickHash == null) return null;
        var twins = c.Query<(string Root, string RelPath)>("""
            SELECT s.root, m.rel_path FROM media m JOIN source s ON s.id=m.source_id
            WHERE m.quick_hash=@QuickHash AND m.size=@Size AND m.missing=0 AND s.kind='local' AND s.enabled=1
            """, new { item.QuickHash, item.Size });
        return twins.Select(t => Path.Combine(t.Root, t.RelPath.Replace('/', Path.DirectorySeparatorChar)))
            .FirstOrDefault(path => new FileInfo(path) is { Exists: true } f && f.Length == item.Size);
    }

    public List<MediaItem> Query(MediaFilter filter, int limit = int.MaxValue)
    {
        var sql = new StringBuilder($"SELECT {MediaColumns}, s.root AS SourceRoot, s.remote AS SourceRemote FROM media m JOIN source s ON s.id=m.source_id");
        var p = new DynamicParameters();
        if (filter.BucketId is { } bucketId)
        {
            sql.Append(" JOIN bucket_item b ON b.media_id=m.id AND b.bucket_id=@bucketId");
            p.Add("bucketId", bucketId);
        }
        sql.Append(" WHERE m.missing=0 AND s.enabled=1");
        if (filter.SourceId is { } sourceId) { sql.Append(" AND m.source_id=@sourceId"); p.Add("sourceId", sourceId); }
        // The path starts with the folder: compared as it is (LIKE would read _ in "112___10" as any letter).
        if (filter.Folder is { Length: > 0 } folder)
        {
            sql.Append(" AND substr(m.rel_path,1,@folderLength)=@folderPrefix");
            p.Add("folderLength", folder.Length + 1);
            p.Add("folderPrefix", folder + "/");
        }
        if (filter.Folders.Count > 0)
        {
            sql.Append(" AND (");
            for (var i = 0; i < filter.Folders.Count; i++)
            {
                var (inSource, inFolder) = (filter.Folders[i].SourceId, filter.Folders[i].Folder.Trim('/'));
                sql.Append(i == 0 ? "" : " OR ").Append($"(m.source_id=@inSource{i}");
                p.Add("inSource" + i, inSource);
                if (inFolder.Length > 0)
                {
                    sql.Append($" AND substr(m.rel_path,1,@inLength{i})=@inPrefix{i}");
                    p.Add("inLength" + i, inFolder.Length + 1);
                    p.Add("inPrefix" + i, inFolder + "/");
                }
                sql.Append(')');
            }
            sql.Append(')');
        }
        if (filter.Ids is { } ids) { sql.Append(" AND m.id IN @ids"); p.Add("ids", ids); }
        if (filter.Kind is { } kind) { sql.Append(" AND m.kind=@kind"); p.Add("kind", (int)kind); }
        if (filter.From is { } from) { sql.Append(" AND m.taken_at>=@from"); p.Add("from", from); }
        if (filter.To is { } to) { sql.Append(" AND m.taken_at<@to"); p.Add("to", to); }
        if (filter.Spans.Count > 0)
        {
            sql.Append(" AND (");
            for (var i = 0; i < filter.Spans.Count; i++)
            {
                sql.Append(i == 0 ? "" : " OR ").Append($"(m.taken_at>=@spanFrom{i} AND m.taken_at<@spanTo{i})");
                p.Add("spanFrom" + i, filter.Spans[i].From);
                p.Add("spanTo" + i, filter.Spans[i].To);
            }
            sql.Append(')');
        }
        for (var i = 0; i < filter.PersonIds.Count; i++)
        {
            sql.Append($" AND m.id IN (SELECT media_id FROM detection WHERE person_id=@person{i})");
            p.Add("person" + i, filter.PersonIds[i]);
        }
        if (filter.AnyPersonIds.Count > 0)
        {
            sql.Append(" AND m.id IN (SELECT media_id FROM detection WHERE person_id IN @anyPersons)");
            p.Add("anyPersons", filter.AnyPersonIds);
        }
        sql.Append(filter.BucketId is null ? " ORDER BY m.taken_at DESC, m.id DESC" : " ORDER BY b.position, b.added_at");
        if (limit != int.MaxValue) { sql.Append(" LIMIT @limit"); p.Add("limit", limit); }

        using var c = _db.Open();
        return Read(c, sql.ToString(), p);
    }

    /// <summary>
    /// The rows of a query with MediaColumns, SourceRoot and SourceRemote, read straight (a library of millions: no
    /// per row reflection, the strings of the sources and cameras shared).
    /// </summary>
    private static List<MediaItem> Read(System.Data.IDbConnection c, string sql, DynamicParameters p)
    {
        var items = new List<MediaItem>();
        var shared = new Dictionary<string, string>(StringComparer.Ordinal);
        string? Share(System.Data.IDataReader r, int i)
        {
            if (r.IsDBNull(i)) return null;
            var s = r.GetString(i);
            if (shared.TryGetValue(s, out var known)) return known;
            if (shared.Count < 10_000) shared[s] = s;
            return s;
        }
        using var reader = c.ExecuteReader(sql, p);
        while (reader.Read())
        {
            items.Add(new MediaItem
            {
                Id = reader.GetInt64(0), SourceId = reader.GetInt64(1), RelPath = reader.GetString(2), Kind = (MediaKind)reader.GetInt32(3),
                Size = reader.GetInt64(4), Mtime = reader.GetInt64(5), QuickHash = reader.IsDBNull(6) ? null : reader.GetString(6),
                TakenAt = reader.GetInt64(7), Width = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                Height = reader.IsDBNull(9) ? null : reader.GetInt32(9), DurationMs = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                Lat = reader.IsDBNull(11) ? null : reader.GetDouble(11), Lon = reader.IsDBNull(12) ? null : reader.GetDouble(12),
                Camera = Share(reader, 13), ThumbState = reader.GetInt32(14), AnalysisVersion = reader.GetInt32(15),
                Rotation = reader.GetInt32(16), SourceRoot = Share(reader, 17) ?? "", SourceRemote = Share(reader, 18),
            });
        }
        return items;
    }

    public Dictionary<long, MediaItem> Get(IEnumerable<long> ids)
    {
        using var c = _db.Open();
        var result = new Dictionary<long, MediaItem>();
        foreach (var chunk in ids.Distinct().Chunk(500))
        {
            foreach (var r in c.Query<MediaRow>(
                         $"SELECT {MediaColumns}, s.root AS SourceRoot, s.remote AS SourceRemote FROM media m JOIN source s ON s.id=m.source_id WHERE m.id IN @chunk AND m.missing=0",
                         new { chunk }))
                result[r.Id] = r.ToItem();
        }
        return result;
    }

    public MediaItem? Get(long id) => Get([id]).GetValueOrDefault(id);

    public List<MediaItem> PendingThumbs(int limit)
    {
        using var c = _db.Open();
        return c.Query<MediaRow>(
                $"SELECT {MediaColumns}, s.root AS SourceRoot, s.remote AS SourceRemote FROM media m JOIN source s ON s.id=m.source_id " +
                "WHERE m.thumb_state=0 AND m.missing=0 AND m.listed=0 AND s.enabled=1 ORDER BY m.taken_at DESC LIMIT @limit", new { limit })
            .Select(r => r.ToItem()).ToList();
    }

    public void SetThumbState(long id, int state)
    {
        using var c = _db.Open();
        c.Execute("UPDATE media SET thumb_state=@state WHERE id=@id", new { id, state });
    }

    /// <summary>Items with a thumbnail whose analysis is older than the current pipeline.</summary>
    public List<MediaItem> PendingAnalysis(int version, int limit)
    {
        using var c = _db.Open();
        return c.Query<MediaRow>(
                $"SELECT {MediaColumns}, s.root AS SourceRoot, s.remote AS SourceRemote FROM media m JOIN source s ON s.id=m.source_id " +
                "WHERE m.analysis_version<@version AND m.thumb_state=1 AND m.missing=0 AND m.listed=0 AND s.enabled=1 " +
                // Photos first: one is read from its thumbnail in a moment, a video of a cloud folder comes whole. Newest
                // first, the photos of 2017 waited a day behind the camcorder videos of later years.
                "ORDER BY m.kind=2, m.taken_at DESC LIMIT @limit", new { version, limit })
            .Select(r => r.ToItem()).ToList();
    }

    /// <param name="sharedAs">
    /// This computer in a shared library: what another computer found already, or is looking for now, is left out (it
    /// comes from there). Null: the library is not shared.
    /// </param>
    public List<MediaItem> PendingPeople(int peopleVersion, int limit, string? sharedAs = null)
    {
        using var c = _db.Open();
        var others = sharedAs == null ? "" : $"AND NOT {SharedPeople.Given} AND NOT {SharedPeople.WithAnother} ";
        return c.Query<MediaRow>(
                $"SELECT {MediaColumns}, s.root AS SourceRoot, s.remote AS SourceRemote FROM media m JOIN source s ON s.id=m.source_id " +
                "WHERE m.people_version<@peopleVersion AND m.thumb_state=1 AND m.missing=0 AND m.listed=0 AND s.enabled=1 " + others +
                // What the user just turned comes first: they are looking at it.
                "ORDER BY m.rotation<>0 DESC, m.taken_at DESC LIMIT @limit",
                new { peopleVersion, limit, me = sharedAs, now = SharedPeople.Time(DateTimeOffset.UtcNow) })
            .Select(r => r.ToItem()).ToList();
    }

    /// <summary>The people of an item come from another computer of the shared library (see PendingPeople).</summary>
    public bool PeopleFromAnother(long id, int peopleVersion, string sharedAs)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long>($"SELECT COUNT(*) FROM media m WHERE m.id=@id AND ({SharedPeople.Given} OR {SharedPeople.WithAnother})",
            new { id, peopleVersion, me = sharedAs, now = SharedPeople.Time(DateTimeOffset.UtcNow) }) > 0;
    }

    /// <summary>
    /// The user turned a photo or video (degrees clockwise: 0, 90, 180, 270). Kept with the item and said to the
    /// other computers of the library; the same file elsewhere in the library (a folder and its clone in the cloud)
    /// is turned with it. The people are looked for again, on the turned picture. Returns the items turned.
    /// </summary>
    public List<long> SetRotation(long mediaId, int rotation)
    {
        rotation = Media.QuarterTurn.Normal(rotation);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var same = c.Query<(long Id, string? Uid)>("""
            SELECT t.id, t.uid FROM media m
            JOIN media t ON t.id=m.id OR (m.quick_hash IS NOT NULL AND t.quick_hash=m.quick_hash AND t.size=m.size AND t.missing=0)
            WHERE m.id=@mediaId
            """, new { mediaId }, tx).ToList();
        foreach (var (id, uid) in same)
        {
            c.Execute("UPDATE media SET rotation=@rotation, people_version=0 WHERE id=@id", new { id, rotation }, tx);
            if (uid != null) _db.Facts.Set(c, tx, Keys.Media(uid), "rotation", rotation.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        tx.Commit();
        return same.Select(s => s.Id).ToList();
    }

    public int PeopleVersionOf(long id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>("SELECT people_version FROM media WHERE id=@id", new { id });
    }

    /// <param name="failed">The file could not be looked at: done with here, but nothing to give to the other computers.</param>
    public void SetPeopleVersion(long id, int version, bool failed = false)
    {
        using var c = _db.Open();
        c.Execute("UPDATE media SET people_version=@version, people_failed=@failed WHERE id=@id", new { id, version, failed });
    }

    public void SetAnalysisVersion(long id, int version)
    {
        using var c = _db.Open();
        c.Execute("UPDATE media SET analysis_version=@version WHERE id=@id", new { id, version });
    }

    /// <summary>How many items each year has (newest first), for the date filter; month 0 counts whole years.</summary>
    public List<(int Year, int Month, long Count)> DateCounts(int? year = null)
    {
        using var c = _db.Open();
        var part = year == null ? "0" : "CAST(strftime('%m', m.taken_at / 1000, 'unixepoch') AS INTEGER)";
        return c.Query<(long Year, long Month, long Count)>($"""
            SELECT CAST(strftime('%Y', m.taken_at / 1000, 'unixepoch') AS INTEGER) AS y, {part} AS mo, COUNT(*)
            FROM media m JOIN source s ON s.id=m.source_id
            WHERE m.missing=0 AND s.enabled=1 {(year == null ? "" : "AND strftime('%Y', m.taken_at / 1000, 'unixepoch')=@y")}
            GROUP BY y, mo ORDER BY y DESC, mo
            """, new { y = year?.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) })
            .Select(r => ((int)r.Year, (int)r.Month, r.Count)).ToList();
    }

    /// <summary>The GPS positions of the items of these events (days out), for naming where they were.</summary>
    public Dictionary<long, List<(double Lat, double Lon)>> EventPositions(IEnumerable<long> eventIds)
    {
        var ids = eventIds.Distinct().ToList();
        if (ids.Count == 0) return [];
        using var c = _db.Open();
        return c.Query<(long EventId, double Lat, double Lon)>(
                "SELECT event_id, lat, lon FROM media WHERE event_id IN @ids AND lat IS NOT NULL AND lon IS NOT NULL AND missing=0", new { ids })
            .GroupBy(r => r.EventId).ToDictionary(g => g.Key, g => g.Select(r => (r.Lat, r.Lon)).ToList());
    }

    /// <summary>Of these items, the ones the people analysis has not looked at yet (or looks at again).</summary>
    public HashSet<long> NotLookedForPeople(IReadOnlyCollection<long> ids, int peopleVersion)
    {
        var result = new HashSet<long>();
        using var c = _db.Open();
        foreach (var chunk in ids.Chunk(500))
            result.UnionWith(c.Query<long>("SELECT id FROM media WHERE id IN @chunk AND people_version<@peopleVersion", new { chunk, peopleVersion }));
        return result;
    }

    /// <summary>The first and the last year there are photos or videos of; null: an empty library.</summary>
    public (int From, int To)? Years()
    {
        using var c = _db.Open();
        const string where = "FROM media m JOIN source s ON s.id=m.source_id WHERE m.missing=0 AND s.enabled=1";
        if (c.ExecuteScalar<long?>($"SELECT MIN(m.taken_at) {where}") is not { } first) return null;
        var last = c.ExecuteScalar<long>($"SELECT MAX(m.taken_at) {where}");
        return (DateTime.UnixEpoch.AddMilliseconds(first).Year, DateTime.UnixEpoch.AddMilliseconds(last).Year);
    }

    public LibraryStats Stats(int analysisVersion)
    {
        using var c = _db.Open();
        return c.QuerySingle<LibraryStats>("""
            SELECT COUNT(*) AS Total,
                   COALESCE(SUM(m.kind=1),0) AS Photos,
                   COALESCE(SUM(m.kind=2),0) AS Videos,
                   COALESCE(SUM(m.thumb_state<>0),0) AS Thumbnailed,
                   COALESCE(SUM(m.analysis_version>=@analysisVersion),0) AS Analyzed,
                   COALESCE(SUM(m.people_version>=@peopleVersion),0) AS PeopleAnalyzed
            FROM media m JOIN source s ON s.id=m.source_id WHERE m.missing=0 AND s.enabled=1
            """, new { analysisVersion, peopleVersion = Indexer.PeopleVersion });
    }

    /// <summary>
    /// How many photos and videos each step of the analysis still has before it, counted the way the steps pick
    /// them (a file known only from a cloud listing is read first; one without a thumbnail is not analyzed).
    /// </summary>
    public PendingWork Pending(int analysisVersion, string? sharedAs = null)
    {
        using var c = _db.Open();
        var another = sharedAs == null ? "0" : $"({SharedPeople.Given} OR {SharedPeople.WithAnother})";
        return c.QuerySingle<PendingWork>($"""
            SELECT COALESCE(SUM(m.listed=1),0) AS Listed,
                   COALESCE(SUM(m.listed=0 AND m.thumb_state=0),0) AS Thumbnails,
                   COALESCE(SUM(m.listed=0 AND m.thumb_state<>2 AND m.analysis_version<@analysisVersion),0) AS Search,
                   COALESCE(SUM(m.listed=0 AND m.thumb_state<>2 AND m.people_version<@peopleVersion),0) AS People,
                   COALESCE(SUM(CASE WHEN m.listed=0 AND m.thumb_state<>2 AND m.people_version<@peopleVersion THEN {another} END),0) AS PeopleFromAnother
            FROM media m JOIN source s ON s.id=m.source_id WHERE m.missing=0 AND s.enabled=1
            """, new { analysisVersion, peopleVersion = Indexer.PeopleVersion, me = sharedAs, now = SharedPeople.Time(DateTimeOffset.UtcNow) });
    }

    /// <summary>Where the photos and videos each step still has before it are: per folder, the same counts as Pending.</summary>
    public List<PendingFolder> PendingFolders(int analysisVersion)
    {
        using var c = _db.Open();
        // rtrim(path, path without its slashes) leaves the path up to its last slash: the folder the file is in.
        return c.Query<PendingFolder>("""
            SELECT m.source_id AS SourceId, s.name AS Source, rtrim(m.rel_path, replace(m.rel_path, '/', '')) AS Folder,
                   SUM(m.listed=1) AS Listed,
                   SUM(m.listed=0 AND m.thumb_state=0) AS Thumbnails,
                   SUM(m.listed=0 AND m.thumb_state<>2 AND m.analysis_version<@analysisVersion) AS Search,
                   SUM(m.listed=0 AND m.thumb_state<>2 AND m.people_version<@peopleVersion) AS People
            FROM media m JOIN source s ON s.id=m.source_id
            WHERE m.missing=0 AND s.enabled=1 AND (m.listed=1 OR m.thumb_state=0 OR
                  m.thumb_state<>2 AND (m.analysis_version<@analysisVersion OR m.people_version<@peopleVersion))
            GROUP BY m.source_id, Folder
            """, new { analysisVersion, peopleVersion = Indexer.PeopleVersion }).ToList();
    }

    private sealed class MediaRow
    {
        public long Id { get; init; }
        public long SourceId { get; init; }
        public string RelPath { get; init; } = "";
        public int Kind { get; init; }
        public long Size { get; init; }
        public long Mtime { get; init; }
        public string? QuickHash { get; init; }
        public long TakenAt { get; init; }
        public int? Width { get; init; }
        public int? Height { get; init; }
        public long? DurationMs { get; init; }
        public double? Lat { get; init; }
        public double? Lon { get; init; }
        public string? Camera { get; init; }
        public int ThumbState { get; init; }
        public int AnalysisVersion { get; init; }
        public int Rotation { get; init; }
        public string SourceRoot { get; init; } = "";
        public string? SourceRemote { get; init; }

        public MediaItem ToItem() => new()
        {
            Id = Id, SourceId = SourceId, RelPath = RelPath, Kind = (MediaKind)Kind, Size = Size, Mtime = Mtime,
            QuickHash = QuickHash, TakenAt = TakenAt, Width = Width, Height = Height, DurationMs = DurationMs,
            Lat = Lat, Lon = Lon, Camera = Camera, ThumbState = ThumbState, AnalysisVersion = AnalysisVersion,
            Rotation = Rotation, SourceRoot = SourceRoot, SourceRemote = SourceRemote,
        };
    }
}

/// <summary>What each step of the analysis still has to do (see MediaRepository.Pending).</summary>
public sealed class PendingWork
{
    /// <summary>Known from a cloud folder's listing, not read yet.</summary>
    public long Listed { get; init; }
    public long Thumbnails { get; init; }
    public long Search { get; init; }
    public long People { get; init; }
    /// <summary>Of People, those another computer of the shared library found already or looks for: they come from it.</summary>
    public long PeopleFromAnother { get; init; }
}

/// <summary>A folder of a source and how many are right in it (see MediaRepository.FolderCounts).</summary>
public sealed class FolderCount
{
    public long SourceId { get; init; }
    /// <summary>With a slash at its end; empty: the source's own top.</summary>
    public string Folder { get; init; } = "";
    public long Count { get; init; }
}

/// <summary>One folder with what waits in it (see MediaRepository.PendingFolders).</summary>
public sealed class PendingFolder
{
    public long SourceId { get; init; }
    public string Source { get; init; } = "";
    /// <summary>The folder in the source, with a slash at its end; empty: the source's own top.</summary>
    public string Folder { get; init; } = "";
    public long Listed { get; init; }
    public long Thumbnails { get; init; }
    public long Search { get; init; }
    public long People { get; init; }

    /// <summary>As the user knows it: "Photos / 2011 / Greta".</summary>
    public string Place => Folder.Trim('/') is { Length: > 0 } f ? $"{Source} / {f.Replace("/", " / ")}" : Source;
}

public sealed class LibraryStats
{
    public long Total { get; init; }
    public long Photos { get; init; }
    public long Videos { get; init; }
    public long Thumbnailed { get; init; }
    public long Analyzed { get; init; }
    public long PeopleAnalyzed { get; init; }
}
