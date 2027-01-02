using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Dapper;
using MomentFinder.Analysis;
using MomentFinder.Data;
using MomentFinder.Sync;

namespace MomentFinder.People;

/// <summary>How an identity got to a detection (the numbers are stored; which one is trusted more: IdentityService.OncePerPicture).</summary>
public enum AssignSource
{
    User = 1,
    Face = 2,
    Linked = 3,
    Track = 4,
    Outfit = 5,
    /// <summary>
    /// A face like one the user named on the same day (IdentityService.MatchSameDay): the user's one answer stands
    /// for the series, so it is shown as settled, not as a guess. Not stored as the user's word: it follows that
    /// answer when it is corrected.
    /// </summary>
    SameDay = 6,
}

public sealed class Person
{
    public long Id { get; init; }
    public string Name { get; set; } = "";
    public long CreatedAt { get; init; }
    public long? CoverDetectionId { get; set; }
    public bool Hidden { get; set; }
    /// <summary>Filled by ListPersons: photos and videos with this person.</summary>
    public long MediaCount { get; init; }
}

/// <summary>A named face or figure on a photo: how tall it is in the picture (0..1) and how well it is seen.</summary>
public sealed class PhotoLook
{
    public long MediaId { get; init; }
    public long PersonId { get; init; }
    public DetectionKind Kind { get; init; }
    public float H { get; init; }
    public float Quality { get; init; }
}

/// <summary>A detection to store: box normalized to 0..1 of the upright image.</summary>
public sealed record NewDetection(DetectionKind Kind, int TimeMs, float X, float Y, float W, float H, float Score,
    float Quality, float[] Embedding, int? Track, int? LinkedIndex);

/// <summary>Where a person of a video (Track as in NewDetection) is in one analyzed frame.</summary>
public sealed record NewTrackBox(int Track, int TimeMs, float X, float Y, float W, float H);

/// <summary>A stored point of a track's path.</summary>
public sealed record TrackBox(long Track, int TimeMs, float X, float Y, float W, float H);

/// <summary>A stored detection as the identity matching and the UI see it.</summary>
public sealed class DetectionRow
{
    public long Id { get; init; }
    public long MediaId { get; init; }
    public int TimeMs { get; init; }
    public DetectionKind Kind { get; init; }
    public float X { get; init; }
    public float Y { get; init; }
    public float W { get; init; }
    public float H { get; init; }
    public float Score { get; init; }
    public float Quality { get; init; }
    public long? Track { get; init; }
    public long? LinkedId { get; set; }
    public long? Cluster { get; set; }
    public long? PersonId { get; set; }
    public AssignSource? AssignSource { get; set; }
    public float? Confidence { get; set; }
    public bool Confirmed { get; set; }
    public long? SuggestPersonId { get; set; }
    public float? SuggestScore { get; set; }
    public long? EventId { get; init; }
    /// <summary>The folder of its photo or video, as a number per folder (LoadAll): what belongs together without a day out.</summary>
    public long Folder { get; init; }
    public long TakenAt { get; init; }
    public float[] Embedding { get; set; } = [];
}

public sealed class PeopleRepository
{
    private readonly Database _db;

    public PeopleRepository(Database db) => _db = db;

    internal static byte[] ToBlob(float[] v)
    {
        var half = new Half[v.Length];
        TensorPrimitives.ConvertToHalf(v, half);
        return MemoryMarshal.AsBytes(half.AsSpan()).ToArray();
    }

    internal static float[] FromBlob(byte[] blob)
    {
        var half = MemoryMarshal.Cast<byte, Half>(blob);
        var v = new float[half.Length];
        TensorPrimitives.ConvertToSingle(half, v);
        return v;
    }

    // ---- persons ----

    public List<Person> ListPersons(bool includeHidden = false)
    {
        using var c = _db.Open();
        return c.Query<Person>($"""
            SELECT p.id, p.name, p.created_at, p.cover_detection_id, p.hidden,
                   (SELECT COUNT(DISTINCT d.media_id) FROM detection d JOIN media m ON m.id=d.media_id
                    WHERE d.person_id=p.id AND m.missing=0) AS MediaCount
            FROM person p {(includeHidden ? "" : "WHERE p.hidden=0")} ORDER BY p.name
            """).ToList();
    }

    /// <summary>The name alone (ListPersons counts everybody's photos too).</summary>
    public string? NameOf(long id)
    {
        using var c = _db.Open();
        return c.QueryFirstOrDefault<string>("SELECT name FROM person WHERE id=@id", new { id });
    }

    public Person? FindPerson(string name)
    {
        using var c = _db.Open();
        return c.QueryFirstOrDefault<Person>("SELECT id, name, created_at, cover_detection_id, hidden FROM person WHERE name=@name", new { name = name.Trim() });
    }

    public Person CreatePerson(string name, bool hidden = false)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var uid = Keys.NewUid();
        var id = c.ExecuteScalar<long>("INSERT INTO person(name, created_at, hidden, uid) VALUES(@name, @now, @hidden, @uid) RETURNING id",
            new { name = name.Trim(), now, hidden, uid }, tx);
        _db.Facts.Set(c, tx, Keys.Person(uid), "name", name.Trim());
        if (hidden) _db.Facts.Set(c, tx, Keys.Person(uid), "hidden", "1");
        tx.Commit();
        return new Person { Id = id, Name = name.Trim(), CreatedAt = now, Hidden = hidden };
    }

    public Person FindOrCreatePerson(string name) => FindPerson(name) ?? CreatePerson(name);

    /// <summary>The hidden person that collects faces of strangers, so they do not come back as unnamed groups.</summary>
    public Person Strangers() => ListPersons(true).FirstOrDefault(p => p.Hidden) ?? CreatePerson("(strangers)", hidden: true);

    public void RenamePerson(long id, string name)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE person SET name=@name WHERE id=@id", new { id, name = name.Trim() }, tx);
        if (PersonFacts.PersonUid(c, tx, id) is { } uid) _db.Facts.Set(c, tx, Keys.Person(uid), "name", name.Trim());
        tx.Commit();
    }

    /// <summary>Everything of "from" goes to "into" (two names for one person); "from" is deleted.</summary>
    public void MergePersons(long from, long into)
    {
        if (from == into) return;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE detection SET person_id=@into WHERE person_id=@from", new { from, into }, tx);
        c.Execute("UPDATE detection SET suggest_person_id=NULL, suggest_score=NULL WHERE suggest_person_id=@from", new { from }, tx);
        c.Execute("INSERT OR IGNORE INTO rejection(detection_id, person_id) SELECT detection_id, @into FROM rejection WHERE person_id=@from", new { from, into }, tx);
        // Everywhere: what anybody says of the old person is said of the new one.
        if (PersonFacts.PersonUid(c, tx, from) is { } fromUid && PersonFacts.PersonUid(c, tx, into) is { } intoUid)
        {
            c.Execute("INSERT OR REPLACE INTO person_alias(from_uid, into_uid) VALUES(@fromUid, @intoUid)", new { fromUid, intoUid }, tx);
            _db.Facts.Set(c, tx, Keys.Person(fromUid), "into", intoUid);
        }
        c.Execute("DELETE FROM person WHERE id=@from", new { from }, tx);
        tx.Commit();
    }

    public void DeletePerson(long id)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE detection SET person_id=NULL, assign_source=NULL, confidence=NULL, confirmed=0 WHERE person_id=@id", new { id }, tx);
        if (PersonFacts.PersonUid(c, tx, id) is { } uid) _db.Facts.Set(c, tx, Keys.Person(uid), "deleted", "1");
        c.Execute("DELETE FROM person WHERE id=@id", new { id }, tx);
        tx.Commit();
    }

    public void SetCover(long personId, long detectionId)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        c.Execute("UPDATE person SET cover_detection_id=@detectionId WHERE id=@personId", new { personId, detectionId }, tx);
        if (PersonFacts.PersonUid(c, tx, personId) is { } uid && PersonFacts.DetectionKeys(c, tx, [detectionId]) is [var key])
            _db.Facts.Set(c, tx, Keys.Person(uid), "cover", key.Key);
        tx.Commit();
    }

    // ---- detections ----

    /// <summary>
    /// Replaces the detections of a media item (new analysis). What the user confirmed survives when a new
    /// detection lies at the same place (same frame, boxes overlapping), or a new track passes through it.
    /// </summary>
    /// <param name="oldTimeShiftMs">How much later the old detections really were than their stored time (an older analysis).</param>
    public List<long> ReplaceDetections(long mediaId, IReadOnlyList<NewDetection> detections, IReadOnlyList<NewTrackBox>? paths = null,
        int oldTimeShiftMs = 0)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var old = c.Query<(long Id, long Kind, long TimeMs, double X, double Y, double W, double H, long PersonId, byte[] Embedding)>(
            "SELECT id, kind, time_ms, x, y, w, h, person_id, embedding FROM detection WHERE media_id=@mediaId AND confirmed=1 AND person_id IS NOT NULL",
            new { mediaId }, tx).ToList();
        c.Execute("DELETE FROM detection WHERE media_id=@mediaId", new { mediaId }, tx);
        var ids = new List<long>();
        var carriedOld = new HashSet<long>();
        foreach (var d in detections)
        {
            // Old times shifted: the same stored time is another moment, only the paths below can tell.
            var carried = oldTimeShiftMs != 0 ? default : old.FirstOrDefault(o => o.Kind == (long)d.Kind && o.TimeMs == d.TimeMs &&
                new Box((float)o.X, (float)o.Y, (float)o.W, (float)o.H).Iou(new Box(d.X, d.Y, d.W, d.H)) > 0.5f);
            if (carried.Id != 0) carriedOld.Add(carried.Id);
            ids.Add(c.ExecuteScalar<long>("""
                INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, track, embedding,
                                      person_id, assign_source, confidence, confirmed)
                VALUES(@mediaId, @TimeMs, @Kind, @X, @Y, @W, @H, @Score, @Quality, @track, @embedding,
                       @person, @source, @confidence, @confirmed)
                RETURNING id
                """, new
            {
                mediaId, d.TimeMs, Kind = (int)d.Kind, d.X, d.Y, d.W, d.H, d.Score, d.Quality,
                track = (int?)null, embedding = ToBlob(d.Embedding),
                person = carried.Id != 0 ? carried.PersonId : (long?)null,
                source = carried.Id != 0 ? (int)AssignSource.User : (int?)null,
                confidence = carried.Id != 0 ? 1.0 : (double?)null,
                confirmed = carried.Id != 0,
            }, tx));
        }
        for (var i = 0; i < detections.Count; i++)
        {
            if (detections[i].LinkedIndex is { } li)
                c.Execute("UPDATE detection SET linked_id=@l WHERE id=@id", new { id = ids[i], l = ids[li] }, tx);
        }
        // Tracks are numbered per video; make them unique in the library by the first detection id.
        var firstOfTrack = new Dictionary<int, long>();
        for (var i = 0; i < detections.Count; i++)
        {
            if (detections[i].Track is not { } t) continue;
            if (!firstOfTrack.TryGetValue(t, out var first)) firstOfTrack[t] = first = ids[i];
            c.Execute("UPDATE detection SET track=@first WHERE id=@id", new { first, id = ids[i] }, tx);
        }
        c.Execute("DELETE FROM track_box WHERE media_id=@mediaId", new { mediaId }, tx);
        foreach (var p in paths ?? [])
        {
            if (!firstOfTrack.TryGetValue(p.Track, out var track)) continue;
            c.Execute("INSERT INTO track_box(media_id, track, time_ms, x, y, w, h) VALUES(@mediaId, @track, @TimeMs, @X, @Y, @W, @H)",
                new { mediaId, track, p.TimeMs, p.X, p.Y, p.W, p.H }, tx);
        }
        // A confirmation whose detection is gone: the new track passing through the same place takes it
        // (its path at the old detection's real time, between two analyzed frames if need be).
        var tracks = (paths ?? []).Where(p => firstOfTrack.ContainsKey(p.Track)).GroupBy(p => p.Track)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.TimeMs).ToList());
        foreach (var o in old.Where(o => !carriedOld.Contains(o.Id)))
        {
            var box = new Box((float)o.X, (float)o.Y, (float)o.W, (float)o.H);
            var at = (int)o.TimeMs + oldTimeShiftMs;
            var hit = tracks.Select(t => (Track: t.Key, Box: PathAt(t.Value, at)))
                .Where(t => t.Box != null)
                .Select(t =>
                {
                    var path = t.Box!.Value;
                    // A confirmed face: the path is its body, the face sits in its upper part.
                    var faceInside = o.Kind == (long)DetectionKind.Face && path.Contains(box.X + box.W / 2, box.Y + box.H / 2) &&
                                     box.Y + box.H / 2 < path.Y + path.H * 0.5f;
                    return (t.Track, Iou: Math.Max(box.Iou(path), faceInside ? 0.6f : 0f));
                })
                .Where(x => x.Iou > 0.5f).OrderByDescending(x => x.Iou).FirstOrDefault();
            if (hit.Iou == 0) continue;
            var target = Enumerable.Range(0, detections.Count).Where(i => detections[i].Track == hit.Track)
                .OrderByDescending(i => (long)detections[i].Kind == o.Kind).ThenByDescending(i => detections[i].Quality).First();
            c.Execute("UPDATE detection SET person_id=@PersonId, assign_source=@source, confidence=1, confirmed=1 WHERE id=@id AND confirmed=0",
                new { o.PersonId, source = (int)AssignSource.User, id = ids[target] }, tx);
            carriedOld.Add(o.Id);
        }
        // Still without a place (the new analysis looks at other moments and sees small or far people differently):
        // the detection in this item that looks the same, clearly more than anybody else.
        foreach (var o in old.Where(o => !carriedOld.Contains(o.Id) && o.Embedding is { Length: > 0 }))
        {
            var embedding = FromBlob(o.Embedding);
            var scored = Enumerable.Range(0, detections.Count)
                .Where(i => (long)detections[i].Kind == o.Kind && detections[i].Embedding.Length == embedding.Length)
                .Select(i => (Index: i, Score: TensorPrimitives.Dot(embedding, detections[i].Embedding), Group: detections[i].Track ?? -i - 1))
                .GroupBy(x => x.Group).Select(g => g.MaxBy(x => x.Score))
                .OrderByDescending(x => x.Score).ToList();
            if (scored.Count == 0) continue;
            var same = o.Kind == (long)DetectionKind.Face ? 0.45f : 0.72f;
            var second = scored.Count > 1 ? scored[1].Score : 0;
            if (scored[0].Score < same || scored[0].Score - second < 0.06f) continue;
            c.Execute("UPDATE detection SET person_id=@PersonId, assign_source=@source, confidence=1, confirmed=1 WHERE id=@id AND confirmed=0",
                new { o.PersonId, source = (int)AssignSource.User, id = ids[scored[0].Index] }, tx);
            carriedOld.Add(o.Id);
        }
        // What anybody said of this photo's faces and figures, here or on another computer (also before it was
        // analyzed here, and the "not X" that the new detections would otherwise have lost).
        FactApplier.PeopleOf(c, tx, mediaId);
        tx.Commit();
        return ids;
    }

    /// <summary>What was found in a media item, as ReplaceDetections takes it (for the other computers), with the detections' ids.</summary>
    public (List<NewDetection> Detections, List<NewTrackBox> Paths, List<long> Ids) FoundIn(long mediaId)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction(deferred: true);
        var rows = c.Query<(long Id, long TimeMs, long Kind, double X, double Y, double W, double H, double Score, double Quality, long? Track, long? LinkedId, byte[] Embedding)>("""
            SELECT id, time_ms, kind, x, y, w, h, score, quality, track, linked_id, embedding FROM detection WHERE media_id=@mediaId ORDER BY id
            """, new { mediaId }, tx).ToList();
        var index = rows.Select((r, i) => (r.Id, i)).ToDictionary(r => r.Id, r => r.i);
        var tracks = rows.Where(r => r.Track != null).Select(r => r.Track!.Value).Distinct().Select((t, i) => (t, i)).ToDictionary(t => t.t, t => t.i);
        var detections = rows.Select(r => new NewDetection((DetectionKind)r.Kind, (int)r.TimeMs, (float)r.X, (float)r.Y, (float)r.W, (float)r.H,
            (float)r.Score, (float)r.Quality, FromBlob(r.Embedding), r.Track is { } t ? tracks[t] : null,
            r.LinkedId is { } l && index.TryGetValue(l, out var li) ? li : null)).ToList();
        var paths = c.Query<(long Track, long TimeMs, double X, double Y, double W, double H)>(
                "SELECT track, time_ms, x, y, w, h FROM track_box WHERE media_id=@mediaId ORDER BY track, time_ms", new { mediaId }, tx)
            .Where(p => tracks.ContainsKey(p.Track))
            .Select(p => new NewTrackBox(tracks[p.Track], (int)p.TimeMs, (float)p.X, (float)p.Y, (float)p.W, (float)p.H)).ToList();
        return (detections, paths, rows.Select(r => r.Id).ToList());
    }

    /// <summary>Which people analysis a media item had (an older one stored video times differently).</summary>
    public int PeopleVersionOf(long mediaId)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<int>("SELECT people_version FROM media WHERE id=@mediaId", new { mediaId });
    }

    /// <summary>Where a track is at a time: between two of its points proportionally; outside them, none.</summary>
    private static Box? PathAt(List<NewTrackBox> path, int time)
    {
        if (path.Count == 0 || time < path[0].TimeMs - 1000 || time > path[^1].TimeMs + 1000) return null;
        var after = path.FindIndex(p => p.TimeMs >= time);
        if (after <= 0) { var e = after == 0 ? path[0] : path[^1]; return new Box(e.X, e.Y, e.W, e.H); }
        var (a, b) = (path[after - 1], path[after]);
        var f = (float)(time - a.TimeMs) / Math.Max(1, b.TimeMs - a.TimeMs);
        return new Box(a.X + (b.X - a.X) * f, a.Y + (b.Y - a.Y) * f, a.W + (b.W - a.W) * f, a.H + (b.H - a.H) * f);
    }

    /// <summary>The paths of the people of a video, by track and time.</summary>
    public List<TrackBox> TrackPaths(long mediaId)
    {
        using var c = _db.Open();
        return c.Query<(long Track, long TimeMs, double X, double Y, double W, double H)>(
                "SELECT track, time_ms, x, y, w, h FROM track_box WHERE media_id=@mediaId ORDER BY track, time_ms", new { mediaId })
            .Select(r => new TrackBox(r.Track, (int)r.TimeMs, (float)r.X, (float)r.Y, (float)r.W, (float)r.H)).ToList();
    }

    /// <summary>The tracks of a video a face was seen on.</summary>
    public HashSet<long> FacedTracks(long mediaId)
    {
        using var c = _db.Open();
        return c.Query<long>("SELECT DISTINCT track FROM detection WHERE media_id=@mediaId AND kind=@face AND track IS NOT NULL",
            new { mediaId, face = (int)DetectionKind.Face }).ToHashSet();
    }

    /// <summary>The tracks of a video that have a name (a named person who is not hidden), with who it is.</summary>
    public Dictionary<long, long> NamedTracks(long mediaId)
    {
        using var c = _db.Open();
        return c.Query<(long Track, long PersonId)>("""
                SELECT d.track, MIN(d.person_id) FROM detection d JOIN person p ON p.id=d.person_id AND p.hidden=0
                WHERE d.media_id=@mediaId AND d.track IS NOT NULL GROUP BY d.track
                """, new { mediaId })
            .ToDictionary(r => r.Track, r => r.PersonId);
    }

    /// <summary>Who is on which item (named, not hidden people), for grouping by person.</summary>
    public Dictionary<long, List<long>> PersonsByMedia()
    {
        using var c = _db.Open();
        return c.Query<(long MediaId, long PersonId)>("""
                SELECT DISTINCT d.media_id, d.person_id FROM detection d JOIN person p ON p.id=d.person_id AND p.hidden=0
                """)
            .GroupBy(r => r.MediaId).ToDictionary(g => g.Key, g => g.Select(r => r.PersonId).ToList());
    }

    /// <summary>
    /// The named people seen in these media, for choosing whose moments to play: also those the analysis only
    /// suggests ("Zuzka??" on the box), so what the boxes show can be chosen.
    /// </summary>
    public List<long> PersonsIn(IEnumerable<long> mediaIds)
    {
        var ids = mediaIds.ToList();
        if (ids.Count == 0) return [];
        using var c = _db.Open();
        if (ids.Count > 500)
        {
            // Thousands of media (a whole large library): SQLite allows no IN list that long, so who is where
            // is read once from the indexes and counted here.
            var wanted = ids.ToHashSet();
            return c.Query<(long PersonId, long MediaId)>("""
                    SELECT person_id, media_id FROM detection WHERE person_id IS NOT NULL
                    UNION SELECT suggest_person_id, media_id FROM detection WHERE person_id IS NULL AND suggest_person_id IS NOT NULL
                    """)
                .Where(r => wanted.Contains(r.MediaId))
                .GroupBy(r => r.PersonId)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .Intersect(c.Query<long>("SELECT id FROM person WHERE hidden=0"))
                .ToList();
        }
        return c.Query<long>("""
            SELECT p.id FROM detection d JOIN person p ON p.id=COALESCE(d.person_id, d.suggest_person_id) AND p.hidden=0
            WHERE d.media_id IN @ids GROUP BY p.id ORDER BY COUNT(DISTINCT d.media_id) DESC
            """, new { ids }).ToList();
    }

    /// <summary>All detections with their media's event and time, for the identity matching.</summary>
    public List<DetectionRow> LoadAll() => Load("1=1", null);

    /// <summary>
    /// The faces found on the day out this detection's photo or video belongs to (without a day out: in its folder)
    /// and the figures the user named there, as LoadAll gives them: what an answer is matched against at once
    /// (IdentityService.MatchDayOf).
    /// </summary>
    public List<DetectionRow> DayOf(long detectionId)
    {
        (long? EventId, long SourceId, string? RelPath) at;
        using (var c = _db.Open())
            at = c.QueryFirstOrDefault<(long?, long, string?)>(
                "SELECT m.event_id, m.source_id, m.rel_path FROM detection d JOIN media m ON m.id=d.media_id WHERE d.id=@detectionId", new { detectionId });
        if (at.RelPath == null) return [];
        const string needed = "(d.kind=@face OR d.confirmed=1)";
        var face = (int)DetectionKind.Face;
        if (at.EventId is { } eventId) return Load($"m.event_id=@eventId AND {needed}", new { eventId, face });
        var folder = at.RelPath[..(at.RelPath.LastIndexOfAny(['/', '\\']) + 1)];
        return Load($"""
            m.event_id IS NULL AND m.source_id=@SourceId AND substr(m.rel_path, 1, @n)=@folder
            AND instr(substr(m.rel_path, @n + 1), '/')=0 AND instr(substr(m.rel_path, @n + 1), char(92))=0 AND {needed}
            """, new { at.SourceId, folder, n = folder.Length, face });
    }

    /// <summary>These detections, as LoadAll gives them (with what they look like and their day out).</summary>
    public List<DetectionRow> Load(IEnumerable<long> detectionIds) =>
        detectionIds.Distinct().Chunk(500).SelectMany(ids => Load("d.id IN @ids", new { ids })).ToList();

    /// <summary>
    /// The faces the named people are known by, at most so many of each, the surest first: those the user said
    /// (confirmed, or the clear face on a figure the user named: IdentityService.FacesOfNamedFigures), then the
    /// clear ones the matching is this sure of.
    /// </summary>
    public List<DetectionRow> KnownFaces(float sure, int ofEach) => Load("""
        d.id IN (SELECT id FROM (
            SELECT id, ROW_NUMBER() OVER (PARTITION BY person_id
                       ORDER BY (confirmed=1 OR assign_source=@linked) DESC, quality DESC) AS n
            FROM detection
            WHERE kind=@face AND person_id IS NOT NULL
              AND (confirmed=1 OR (assign_source=@linked AND confidence>=1)
                   OR (assign_source IN (@byFace, @sameDay) AND confidence>=@sure AND quality>=0.3)))
          WHERE n<=@ofEach)
        """, new
    {
        face = (int)DetectionKind.Face, linked = (int)AssignSource.Linked, byFace = (int)AssignSource.Face,
        sameDay = (int)AssignSource.SameDay, sure, ofEach,
    });

    /// <summary>The figures of known people on these days out, except the detections asked about (who else was there, in what clothes).</summary>
    public List<DetectionRow> KnownFiguresOf(IReadOnlyCollection<long> eventIds, IReadOnlyCollection<long> exceptDetectionIds) =>
        eventIds.Count == 0 ? [] : Load("d.kind=@body AND d.person_id IS NOT NULL AND m.event_id IN @eventIds AND d.id NOT IN @exceptDetectionIds",
            new { body = (int)DetectionKind.Body, eventIds, exceptDetectionIds });

    private List<DetectionRow> Load(string where, object? args)
    {
        using var c = _db.Open();
        var rows = new List<DetectionRow>();
        var folders = new Dictionary<(long Source, string Folder), long>();
        var photos = new Dictionary<long, string>();
        using var reader = c.ExecuteReader($"""
            SELECT d.id, d.media_id, d.time_ms, d.kind, d.x, d.y, d.w, d.h, d.score, d.quality, d.track, d.linked_id,
                   d.cluster, d.person_id, d.assign_source, d.confidence, d.confirmed, d.suggest_person_id, d.suggest_score,
                   m.event_id, m.taken_at, d.embedding, m.source_id, m.rel_path, m.uid
            FROM detection d JOIN media m ON m.id=d.media_id WHERE m.missing=0 AND ({where})
            """, args);
        while (reader.Read())
        {
            var path = reader.GetString(23);
            var key = (reader.GetInt64(22), path[..(path.LastIndexOfAny(['/', '\\']) + 1)]);
            if (!folders.TryGetValue(key, out var folder)) folders[key] = folder = folders.Count;
            if (!photos.ContainsKey(reader.GetInt64(1))) photos[reader.GetInt64(1)] = reader.IsDBNull(24) ? "" : reader.GetString(24);
            rows.Add(new DetectionRow
            {
                Id = reader.GetInt64(0), MediaId = reader.GetInt64(1), TimeMs = reader.GetInt32(2),
                Kind = (DetectionKind)reader.GetInt32(3), X = reader.GetFloat(4), Y = reader.GetFloat(5),
                W = reader.GetFloat(6), H = reader.GetFloat(7), Score = reader.GetFloat(8), Quality = reader.GetFloat(9),
                Track = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                LinkedId = reader.IsDBNull(11) ? null : reader.GetInt64(11),
                Cluster = reader.IsDBNull(12) ? null : reader.GetInt64(12),
                PersonId = reader.IsDBNull(13) ? null : reader.GetInt64(13),
                AssignSource = reader.IsDBNull(14) ? null : (AssignSource)reader.GetInt32(14),
                Confidence = reader.IsDBNull(15) ? null : reader.GetFloat(15),
                Confirmed = reader.GetInt32(16) != 0,
                SuggestPersonId = reader.IsDBNull(17) ? null : reader.GetInt64(17),
                SuggestScore = reader.IsDBNull(18) ? null : reader.GetFloat(18),
                EventId = reader.IsDBNull(19) ? null : reader.GetInt64(19),
                Folder = folder,
                TakenAt = reader.GetInt64(20),
                Embedding = FromBlob((byte[])reader.GetValue(21)),
            });
        }
        // In an order that is the same on every computer of a shared library (the row numbers are not): the matching
        // goes through them one after another, and two computers came to different names from the same faces.
        rows.Sort((a, b) =>
        {
            var c = a.MediaId == b.MediaId ? 0 : string.CompareOrdinal(photos[a.MediaId], photos[b.MediaId]);
            if (c == 0) c = a.TimeMs.CompareTo(b.TimeMs);
            if (c == 0) c = a.Kind.CompareTo(b.Kind);
            if (c == 0) c = a.X.CompareTo(b.X);
            if (c == 0) c = a.Y.CompareTo(b.Y);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        });
        return rows;
    }

    public Dictionary<long, HashSet<long>> Rejections()
    {
        using var c = _db.Open();
        var result = new Dictionary<long, HashSet<long>>();
        foreach (var (d, p) in c.Query<(long, long)>("SELECT detection_id, person_id FROM rejection"))
        {
            if (!result.TryGetValue(d, out var set)) result[d] = set = [];
            set.Add(p);
        }
        return result;
    }

    /// <summary>Writes the automatic results (only rows whose values changed are passed).</summary>
    /// <summary>Faces paired with another body (or none) than when they were analyzed.</summary>
    public void SaveLinks(IEnumerable<DetectionRow> faces)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var f in faces)
            c.Execute("UPDATE detection SET linked_id=@LinkedId WHERE id=@Id", new { f.LinkedId, f.Id }, tx);
        tx.Commit();
    }

    public void SaveAssignments(IEnumerable<DetectionRow> rows)
    {
        // Nothing to write: no transaction, so nothing waits for the write lock.
        if (rows.TryGetNonEnumeratedCount(out var count) && count == 0) return;
        using var c = _db.Open();
        // In parts, with a breath between them: one transaction for a whole library (62 000 rows) held the write lock
        // for 20 s, and whatever the user did meanwhile that writes (naming the next person, a bucket) stood still.
        // The names are worked out again from the answers at any time, so a half written matching does no harm.
        var first = true;
        foreach (var part in rows.Chunk(400))
        {
            if (!first) Thread.Sleep(25);
            first = false;
            using var tx = c.BeginTransaction();
            foreach (var r in part)
                c.Execute("""
                    UPDATE detection SET cluster=@Cluster, person_id=@PersonId, assign_source=@source, confidence=@Confidence,
                           suggest_person_id=@SuggestPersonId, suggest_score=@SuggestScore WHERE id=@Id AND confirmed=0
                    """, new { r.Cluster, r.PersonId, source = (int?)r.AssignSource, r.Confidence, r.SuggestPersonId, r.SuggestScore, r.Id }, tx);
            tx.Commit();
        }
    }

    /// <summary>The user says who it is: confirmed, never changed by the automatic matching.</summary>
    public void Confirm(IEnumerable<long> detectionIds, long personId)
    {
        var ids = detectionIds.ToList();
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        // The answer may come from a screen read a while ago: the person merged or deleted on another computer meanwhile.
        if (PersonFacts.PersonUid(c, tx, personId) == null) return;
        PersonFacts.Say(c, tx, _db.Facts, ids, personId, PersonFacts.Yes);
        foreach (var id in ids)
        {
            c.Execute("""
                UPDATE detection SET person_id=@personId, assign_source=1, confidence=1, confirmed=1,
                       suggest_person_id=NULL, suggest_score=NULL WHERE id=@id
                """, new { id, personId }, tx);
            c.Execute("DELETE FROM rejection WHERE detection_id=@id AND person_id=@personId", new { id, personId }, tx);
        }
        tx.Commit();
    }

    /// <summary>A detection with everything that is the same person in that moment: its video track and the faces on it.</summary>
    public List<long> SamePersonDetectionIds(long detectionId)
    {
        using var c = _db.Open();
        return c.Query<long>("""
            WITH d AS (SELECT id, track, linked_id FROM detection WHERE id=@detectionId),
                 t AS (SELECT x.id FROM detection x, d WHERE x.id=d.id OR (d.track IS NOT NULL AND x.track=d.track))
            SELECT id FROM t
            UNION SELECT f.id FROM detection f WHERE f.linked_id IN (SELECT id FROM t)
            UNION SELECT linked_id FROM detection WHERE id IN (SELECT id FROM t) AND linked_id IS NOT NULL
            """, new { detectionId }).ToList();
    }

    /// <summary>Who these detections were confirmed as (to correct a mistake on a whole track).</summary>
    public List<long> ConfirmedPersonsOf(IReadOnlyList<long> detectionIds)
    {
        if (detectionIds.Count == 0) return [];
        using var c = _db.Open();
        return c.Query<long>("SELECT DISTINCT person_id FROM detection WHERE id IN @detectionIds AND confirmed=1 AND person_id IS NOT NULL",
            new { detectionIds }).ToList();
    }

    /// <summary>"Not this person": the detection is freed and never offered for that person again.</summary>
    public void Reject(IEnumerable<long> detectionIds, long personId)
    {
        var ids = detectionIds.ToList();
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        // As in Confirm; and a photo turned or analyzed again has new detections, the old ones on the screen are gone.
        if (PersonFacts.PersonUid(c, tx, personId) == null) return;
        PersonFacts.Say(c, tx, _db.Facts, ids, personId, PersonFacts.No);
        foreach (var id in ids)
        {
            c.Execute("INSERT OR IGNORE INTO rejection(detection_id, person_id) SELECT id, @personId FROM detection WHERE id=@id", new { id, personId }, tx);
            c.Execute("""
                UPDATE detection SET person_id=CASE WHEN person_id=@personId THEN NULL ELSE person_id END,
                       assign_source=CASE WHEN person_id=@personId THEN NULL ELSE assign_source END,
                       confirmed=CASE WHEN person_id=@personId THEN 0 ELSE confirmed END,
                       suggest_person_id=CASE WHEN suggest_person_id=@personId THEN NULL ELSE suggest_person_id END
                WHERE id=@id
                """, new { id, personId }, tx);
        }
        tx.Commit();
    }

    public List<DetectionRow> DetectionsOfMedia(long mediaId)
    {
        using var c = _db.Open();
        return c.Query<DetectionRow>("""
            SELECT id, media_id, time_ms, kind, x, y, w, h, score, quality, track, linked_id, cluster, person_id,
                   assign_source, confidence, confirmed, suggest_person_id, suggest_score
            FROM detection WHERE media_id=@mediaId ORDER BY time_ms, kind
            """, new { mediaId }).ToList();
    }

    /// <summary>Detections for a gallery of crops: of a person, of an unnamed group, best first.</summary>
    public List<DetectionRow> Detections(long? personId = null, long? cluster = null, DetectionKind? kind = null, int limit = 500)
    {
        using var c = _db.Open();
        var where = new List<string> { "m.missing=0" };
        if (personId != null) where.Add("d.person_id=@personId");
        if (cluster != null) where.Add("d.cluster=@cluster");
        if (kind != null) where.Add("d.kind=@kind");
        return c.Query<DetectionRow>($"""
            SELECT d.id, d.media_id, d.time_ms, d.kind, d.x, d.y, d.w, d.h, d.score, d.quality, d.track, d.linked_id,
                   d.cluster, d.person_id, d.assign_source, d.confidence, d.confirmed, d.suggest_person_id, d.suggest_score,
                   m.taken_at AS TakenAt
            FROM detection d JOIN media m ON m.id=d.media_id
            WHERE {string.Join(" AND ", where)}
            ORDER BY d.confirmed DESC, d.quality DESC LIMIT @limit
            """, new { personId, cluster, kind = (int?)kind, limit }).ToList();
    }

    public sealed class ClusterInfo
    {
        public long Cluster { get; init; }
        public long Faces { get; init; }
        public long Media { get; init; }
        /// <summary>Of Media, how many are videos.</summary>
        public long Videos { get; init; }
        public long CoverId { get; init; }
    }

    /// <summary>
    /// Groups of faces nobody named yet, biggest first. A group the review asks about already (half of its faces or
    /// more are guesses there) is not asked about here too: it comes back when those answers were No.
    /// </summary>
    public List<ClusterInfo> UnnamedClusters()
    {
        using var c = _db.Open();
        return c.Query<ClusterInfo>("""
            SELECT d.cluster AS Cluster, COUNT(*) AS Faces, COUNT(DISTINCT d.media_id) AS Media,
                   COUNT(DISTINCT CASE WHEN m.kind=@video THEN d.media_id END) AS Videos,
                   (SELECT d2.id FROM detection d2 WHERE d2.cluster=d.cluster ORDER BY d2.quality DESC LIMIT 1) AS CoverId
            FROM detection d JOIN media m ON m.id=d.media_id
            WHERE d.kind=@face AND d.cluster IS NOT NULL AND d.person_id IS NULL AND m.missing=0
            GROUP BY d.cluster
            HAVING COUNT(DISTINCT d.media_id) >= 2
               AND 2 * SUM(d.suggest_person_id IS NOT NULL AND d.suggest_person_id IN (SELECT id FROM person WHERE hidden=0)) < COUNT(*)
            ORDER BY Media DESC
            """, new { face = (int)DetectionKind.Face, video = (int)Library.MediaKind.Video }).ToList();
    }

    public sealed class FigureInfo
    {
        /// <summary>The group of alike figures (IdentityService.ClusterFigures).</summary>
        public long GroupKey { get; init; }
        public long MediaId { get; init; }
        public long CoverId { get; init; }
        public int TimeMs { get; init; }
        public long Media { get; init; }
        public long Tracks { get; init; }
        /// <summary>The day out (see EventBuilder) the figure belongs to; 0 without one.</summary>
        public long EventId { get; init; }
        public long TakenAt { get; init; }
    }

    /// <summary>
    /// People nobody named whose face does not identify them (helmet and goggles, seen from behind, too small):
    /// groups of alike figures of one event, the clearest first. A group whose face is already among the
    /// groups of faces is left to that group, and one the review asks about already (half of its appearances or
    /// more are guesses there) to the review.
    /// </summary>
    public List<FigureInfo> UnnamedFigures(IReadOnlySet<long> faceClusters, int limit = 2000)
    {
        using var c = _db.Open();
        var members = c.Query<(long Cluster, long Id, long? Track, long MediaId, int TimeMs, double Quality, long EventId, long TakenAt, bool Guessed)>("""
            SELECT d.cluster, d.id, d.track, d.media_id, d.time_ms, d.quality, COALESCE(m.event_id, 0), m.taken_at,
                   d.suggest_person_id IS NOT NULL AND d.suggest_person_id IN (SELECT id FROM person WHERE hidden=0)
            FROM detection d JOIN media m ON m.id=d.media_id
            WHERE d.kind=@body AND d.cluster IS NOT NULL AND d.person_id IS NULL AND m.missing=0
            """, new { body = (int)DetectionKind.Body }).ToList();
        var skip = new HashSet<long>();
        if (faceClusters.Count > 0)
            foreach (var (track, linked) in c.Query<(long? Track, long? Linked)>(
                         "SELECT track, linked_id FROM detection WHERE kind=@face AND person_id IS NULL AND cluster IN @faceClusters",
                         new { face = (int)DetectionKind.Face, faceClusters }))
            {
                if (track is { } t) skip.Add(t);
                if (linked is { } l) skip.Add(l);
            }
        return members.GroupBy(m => m.Cluster)
            .Where(g => !g.Any(m => skip.Contains(m.Id) || m.Track is { } t && skip.Contains(t)))
            .Where(g => 2 * g.Where(m => m.Guessed).Select(m => m.Track ?? m.Id).Distinct().Count() < g.Select(m => m.Track ?? m.Id).Distinct().Count())
            .Select(g =>
            {
                var cover = g.MaxBy(m => m.Quality);
                return (Quality: cover.Quality, Info: new FigureInfo
                {
                    GroupKey = g.Key, MediaId = cover.MediaId, CoverId = cover.Id, TimeMs = cover.TimeMs,
                    Media = g.Select(m => m.MediaId).Distinct().Count(), Tracks = g.Select(m => m.Track ?? m.Id).Distinct().Count(),
                    EventId = cover.EventId, TakenAt = cover.TakenAt,
                });
            })
            .OrderByDescending(x => x.Info.Tracks).ThenByDescending(x => x.Quality)
            .Take(limit).Select(x => x.Info).ToList();
    }

    /// <summary>The unnamed detections of a group of figures: its bodies and the faces on them or on their tracks.</summary>
    public List<long> FigureDetectionIds(long groupKey)
    {
        using var c = _db.Open();
        return c.Query<long>("""
            WITH b AS (SELECT id, track FROM detection WHERE kind=@body AND cluster=@groupKey AND person_id IS NULL)
            SELECT id FROM b
            UNION
            SELECT f.id FROM detection f WHERE f.kind=@face AND f.person_id IS NULL
              AND (f.linked_id IN (SELECT id FROM b) OR f.track IN (SELECT track FROM b WHERE track IS NOT NULL))
            """, new { groupKey, body = (int)DetectionKind.Body, face = (int)DetectionKind.Face }).ToList();
    }

    /// <summary>The photos and video moments of an unnamed group of faces, the clearest first.</summary>
    /// <summary>Of each photo or video of the group its clearest face: where and when, so the viewer can show it.</summary>
    public List<(long MediaId, int TimeMs, long DetectionId)> ClusterMoments(long cluster, int limit)
    {
        using var c = _db.Open();
        // SQLite takes the bare columns from the row with the MAX.
        return c.Query<(long MediaId, long TimeMs, long DetectionId, double Quality)>("""
            SELECT d.media_id, d.time_ms, d.id, MAX(d.quality) FROM detection d JOIN media m ON m.id=d.media_id
            WHERE d.cluster=@cluster AND d.person_id IS NULL AND m.missing=0
            GROUP BY d.media_id ORDER BY MAX(d.quality) DESC LIMIT @limit
            """, new { cluster, limit }).Select(r => (r.MediaId, (int)r.TimeMs, r.DetectionId)).ToList();
    }

    public List<long> ClusterDetectionIds(long cluster)
    {
        using var c = _db.Open();
        return c.Query<long>("SELECT id FROM detection WHERE cluster=@cluster AND person_id IS NULL", new { cluster }).ToList();
    }

    /// <summary>
    /// Everything the review asks about: the open guesses for people who are not hidden, with their day out (as
    /// LoadAll gives them).
    /// </summary>
    public List<DetectionRow> OpenSuggestions() =>
        Load("d.confirmed=0 AND d.suggest_person_id IN (SELECT id FROM person WHERE hidden=0)", null);

    /// <summary>The appearance vectors of these detections (face or figure), by detection.</summary>
    public Dictionary<long, float[]> Embeddings(IEnumerable<long> detectionIds)
    {
        var ids = detectionIds.ToList();
        if (ids.Count == 0) return [];
        using var c = _db.Open();
        return c.Query<(long Id, byte[] Embedding)>("SELECT id, embedding FROM detection WHERE id IN @ids", new { ids })
            .ToDictionary(r => r.Id, r => FromBlob(r.Embedding));
    }

    /// <summary>How alike two appearance vectors are (cosine similarity, 1 = the same).</summary>
    public static float Similarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : (float)(dot / Math.Sqrt(na * nb));
    }

    public long SuggestionCount()
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long>("""
            SELECT COUNT(*) FROM detection d JOIN media m ON m.id=d.media_id JOIN person p ON p.id=d.suggest_person_id AND p.hidden=0
            WHERE d.suggest_person_id IS NOT NULL AND d.confirmed=0 AND m.missing=0
            """);
    }

    /// <summary>For a video: where each person appears first (playback starts there).</summary>
    /// <summary>
    /// When the people are on screen in each video (or only in that one): the spans of their tracks, widened by the
    /// frame interval (a person is seen at sampled frames only) and merged when they touch. Over the whole library
    /// it reads all the detections (a tenth of a second and more for each person): the viewer asks for its video.
    /// </summary>
    public Dictionary<long, List<(int StartMs, int EndMs)>> PersonSegments(IEnumerable<long> personIds, long? mediaId = null)
    {
        var ids = personIds.ToList();
        if (ids.Count == 0) return [];
        using var c = _db.Open();
        var inVideo = mediaId == null ? "" : "AND media_id=@mediaId";
        var spans = c.Query<(long MediaId, long From, long To, long Duration)>($"""
            SELECT d.media_id, MIN(d.time_ms), MAX(d.time_ms), COALESCE(m.duration_ms, 0)
            FROM detection d JOIN media m ON m.id=d.media_id
            WHERE m.kind=2 {inVideo.Replace("media_id", "d.media_id")}
              AND d.track IN (SELECT track FROM detection WHERE COALESCE(person_id, suggest_person_id) IN @ids AND track IS NOT NULL {inVideo})
            GROUP BY d.media_id, d.track
            """, new { ids, mediaId }).ToList();
        var result = new Dictionary<long, List<(int, int)>>();
        foreach (var video in spans.GroupBy(s => s.MediaId))
        {
            var pad = PeopleAnalyzer.FrameIntervalMs(video.First().Duration);
            var merged = new List<(int Start, int End)>();
            foreach (var s in video.OrderBy(s => s.From))
            {
                var start = (int)Math.Max(0, s.From - pad / 2);
                var end = (int)(s.To + pad);
                if (merged.Count > 0 && start <= merged[^1].End + 1000)
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
                else
                    merged.Add((start, end));
            }
            result[video.Key] = merged;
        }
        return result;
    }

    /// <summary>
    /// How the named people look on photos: one row for each face or figure with a name (of these people; null:
    /// of everybody named), for choosing the photos worth showing.
    /// </summary>
    public List<PhotoLook> PhotoLooks(IReadOnlyCollection<long>? personIds)
    {
        if (personIds is { Count: 0 }) return [];
        var p = new DynamicParameters();
        if (personIds != null) p.Add("personIds", personIds);
        using var c = _db.Open();
        return c.Query<PhotoLook>($"""
            SELECT d.media_id AS MediaId, d.person_id AS PersonId, d.kind AS Kind, d.h AS H, d.quality AS Quality
            FROM detection d
            JOIN person p ON p.id=d.person_id AND p.hidden=0
            JOIN media m ON m.id=d.media_id AND m.kind=1 AND m.missing=0
            {(personIds == null ? "" : "WHERE d.person_id IN @personIds")}
            """, p).ToList();
    }

    /// <summary>
    /// Where the main named person of a photo is: the middle of the biggest named face (a figure when no face has
    /// a name), in parts of the file's width and height; null when nobody is named on it.
    /// </summary>
    public (float X, float Y)? MainFace(long mediaId)
    {
        using var c = _db.Open();
        var box = c.Query<(double X, double Y, double W, double H)>("""
            SELECT d.x, d.y, d.w, d.h FROM detection d JOIN person p ON p.id=d.person_id AND p.hidden=0
            WHERE d.media_id=@mediaId AND d.time_ms=0 ORDER BY d.kind, d.h DESC LIMIT 1
            """, new { mediaId }).ToList();
        return box.Count == 0 ? null : ((float)(box[0].X + box[0].W / 2), (float)(box[0].Y + box[0].H / 2));
    }

    public Dictionary<long, int> FirstAppearance(IEnumerable<long> personIds)
    {
        var ids = personIds.ToList();
        if (ids.Count == 0) return [];
        using var c = _db.Open();
        return c.Query<(long MediaId, long TimeMs)>(
                "SELECT media_id, MIN(time_ms) FROM detection WHERE person_id IN @ids GROUP BY media_id", new { ids })
            .ToDictionary(r => r.MediaId, r => (int)r.TimeMs);
    }
}
