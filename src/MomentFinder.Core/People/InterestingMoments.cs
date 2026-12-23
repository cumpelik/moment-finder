using Dapper;
using MomentFinder.Data;

namespace MomentFinder.People;

/// <summary>A part of a video worth watching: who is in it, and how much it is worth.</summary>
public sealed record Moment(int StartMs, int EndMs, double Score, IReadOnlyList<long> PersonIds);

/// <summary>A video with its moments (in time order) and its score: the higher, the more worth watching.</summary>
public sealed record VideoInterest(long MediaId, double Score, IReadOnlyList<Moment> Moments)
{
    /// <summary>Where the video is best: its moment of the highest score.</summary>
    public Moment Best => Moments.MaxBy(m => m.Score)!;
}

/// <summary>
/// Finds the moments of videos worth watching from what the people analysis knows already (nothing is read again):
/// somebody with a name, big on the screen (not a dot far away), for at least a few seconds. A moment is worth
/// more the longer and the bigger the person is; more named people in it add a little (a group sitting for the
/// camera is not the best moment of the day). A video's score adds its moments up, so a video with several good
/// moments comes before one with a single short one. A video that is in the library twice (a folder and its clone
/// in the cloud) is there once, the copy on this computer first.
/// </summary>
public static class InterestingMoments
{
    /// <summary>Big: at least this part of the picture's height.</summary>
    public const double BigHeight = 0.2;
    /// <summary>A moment lasts at least this long.</summary>
    public const int MinMs = 2000;
    /// <summary>A person at half the picture's height or more counts fully; smaller counts less.</summary>
    private const double FullHeight = 0.5;
    /// <summary>A long moment does not outweigh everything: its length counts up to this.</summary>
    private const double MaxSeconds = 30;
    /// <summary>Played with a little of before and after.</summary>
    private const int PadMs = 1000;
    /// <summary>Another named person in the same moment adds this part of their own worth.</summary>
    private const double OthersWeight = 0.3;

    /// <summary>
    /// In a 360 video a person is a small part of the whole sphere (a skier 15 m away is 0.04 of its height) and the
    /// view can be turned and zoomed to them: seen at this size is enough, and this size counts fully.
    /// </summary>
    public const double BigHeight360 = 0.035, FullHeight360 = 0.2;

    /// <summary>
    /// The one holding the camera (in the hand or on a stick) is at least this tall (part of the sphere's height) on
    /// average: nobody else is that near all the time.
    /// </summary>
    public const double HolderHeight = 0.3;
    /// <summary>
    /// The people analysis of a 360 video looks down to 60 degrees below the horizon (0.83 of the map's height). What
    /// reaches about there all the time is right under the camera: the legs and skis of the one holding it, their
    /// hand, their shadow on the snow. Somebody standing a few metres away reaches about 0.75 (measured on three ski rides).
    /// </summary>
    public const double HolderBottom = 0.79;
    /// <summary>
    /// The analysis finds parts of the one holding the camera as people of their own (a glove, the jacket's front,
    /// the head: the figure is so near that it does not fit one look). A view that followed such a track would be a
    /// close look at the holder: it is one of theirs when the holder's box fills this part of that view on average,
    /// or when it lies in the holder's box (InsidePart of its area) at half of its moments, or touches it at three
    /// of four (an arm with a pole beside the body). Measured on a ski trip of 36 videos: gloves, sleeves and
    /// jacket fronts fill 0.45 to 0.7, a skier a few metres from the holder under 0.3; a friend standing right next
    /// to the holder touched their box at two moments of three at most.
    /// </summary>
    private const double HolderFills = 0.45, InsidePart = 0.8, TouchGap = 0.01;
    /// <summary>
    /// Tall tracks clearly apart (this part of one lies in the other at most), each with a face seen, are different
    /// people very near the camera (in a cabin, at a table): the tallest of them holds it, the others are people as
    /// any. Without a face it is the holder again: the hand on the camera is as tall as a figure, at another side
    /// than the body.
    /// </summary>
    private const double Apart = 0.2;
    /// <summary>The holder's figure is at least this tall: a smaller box of theirs is a part (their track went to the hand for a moment).</summary>
    private const double FigureHeight = 0.2;

    /// <summary>Somebody without a name is followed in a 360 video when seen at least this long (one of the group, not a passer-by).</summary>
    public const int UnnamedMs = 5000;

    private sealed class Row
    {
        public long MediaId { get; init; }
        public long Track { get; init; }
        public long TimeMs { get; init; }
        public double H { get; init; }
        public double W { get; init; }
        /// <summary>Where the box's middle is across the picture (0..1; of a 360 video its direction around).</summary>
        public double Cx { get; init; }
        /// <summary>How low the box reaches (0..1 of the picture's height; of a 360 video 0.5 is the horizon).</summary>
        public double Bottom { get; init; }
        public long PersonId { get; init; }
        public long DurationMs { get; init; }
        public string? QuickHash { get; init; }
        public long Size { get; init; }
        public bool Local { get; init; }
        public string RelPath { get; init; } = "";
    }

    /// <summary>The videos with at least one moment, the best first.</summary>
    public static List<VideoInterest> Find(Database db) => Find(db, null, null);

    /// <summary>An IN list longer than this is not given to SQLite: the rows are picked here instead.</summary>
    private const int MaxInList = 500;

    /// <summary>
    /// The same for a part of the library: only the moments of these people (any of them; null: everybody named),
    /// only in these videos (null: all).
    /// </summary>
    public static List<VideoInterest> Find(Database db, IReadOnlyCollection<long>? personIds, IReadOnlyCollection<long>? mediaIds)
    {
        var rows = Paths(db, personIds, mediaIds);
        var result = new List<(VideoInterest Video, Row First)>();
        foreach (var video in rows.GroupBy(r => r.MediaId))
        {
            var interval = PeopleAnalyzer.FrameIntervalMs(video.First().DurationMs);
            var runs = video.GroupBy(r => r.Track).SelectMany(t => Runs(t.ToList(), interval)).ToList();
            var moments = Merge(runs, video.First().DurationMs);
            if (moments.Count > 0) result.Add((new VideoInterest(video.Key, moments.Sum(m => m.Score), moments), video.First()));
        }
        return result
            .GroupBy(v => v.First.QuickHash is { } hash ? $"{hash}/{v.First.Size}" : $"id/{v.Video.MediaId}")
            .Select(g => g.OrderByDescending(v => v.First.Local).ThenBy(v => v.Video.MediaId).First().Video)
            .OrderByDescending(v => v.Score).ToList();
    }

    /// <summary>
    /// A person followed through a 360 video: one of their tracks while they are seen (at any distance: the view
    /// turns and zooms to them), and the other named people seen at the same time (With).
    /// </summary>
    /// <param name="Height">How tall the person is on average (part of the sphere's height): the one holding the camera is very tall.</param>
    /// <param name="Holder">The one holding the camera (in the hand or on a stick): very tall all the time.</param>
    public sealed record Run360(long MediaId, long Track, long PersonId, int StartMs, int EndMs, double Score, IReadOnlyList<long> With, double Height,
        bool Holder = false)
    {
        public int LengthMs => EndMs - StartMs;
    }

    /// <summary>
    /// The runs of named people in 360 videos, each person by themself (a view follows one person; the others come
    /// into the picture when they are near). When the matching put one person on two tracks at once, the better
    /// seen one is kept. The one holding the camera is one figure (HolderOf) with runs of its own (Holder): what
    /// the analysis found of them besides (a glove, the jacket, the legs under the camera, their shadow) is not
    /// somebody to follow, and is left out.
    /// </summary>
    /// <param name="unnamed">
    /// Also people nobody named yet (PersonId 0), seen for a while (UnnamedMs): somebody passing by is not followed.
    /// </param>
    public static List<Run360> Runs360(Database db, IReadOnlyCollection<long>? personIds, IReadOnlyCollection<long> mediaIds, bool unnamed = false)
    {
        var result = new List<Run360>();
        var paths = Paths(db, null, mediaIds, unnamed);
        if (paths.Count == 0) return result;
        var tallBoxes = TallBoxes(db, mediaIds);
        var people = new PeopleRepository(db);
        foreach (var video in paths.GroupBy(r => r.MediaId))
        {
            var interval = PeopleAnalyzer.FrameIntervalMs(video.First().DurationMs);
            var tallHere = tallBoxes.GetValueOrDefault(video.Key) ?? [];
            var holder = tallHere.Count > 0 ? HolderOf(tallHere, people.FacedTracks(video.Key)) : Holder360.None;
            var holderAt = tallHere.Where(b => holder.Tracks.Contains(b.Track)).ToLookup(b => b.TimeMs);
            // Tall as well, but somebody else (in a cabin): never taken for a part of the one with the camera.
            var beside = tallHere.Select(b => b.Track).Where(t => !holder.Tracks.Contains(t)).ToHashSet();
            var runs = new List<(long Track, Moment Run, double Height, bool Holder)>();
            foreach (var track in video.GroupBy(r => r.Track))
            {
                // The holder's own tracks: their figure stands for them.
                if (holder.Tracks.Contains(track.Key)) continue;
                var path = track.Select(r => (TimeMs: (int)r.TimeMs, r.H)).ToList();
                foreach (var run in Runs(path, interval, track.First().PersonId, BigHeight360, FullHeight360))
                {
                    if (track.First().PersonId == 0 && run.EndMs - run.StartMs < UnnamedMs) continue;
                    var boxes = track.Where(r => r.TimeMs >= run.StartMs && r.TimeMs <= run.EndMs).ToList();
                    if (boxes.Count == 0) continue;
                    // Right under the camera, or a part of the one holding it: theirs, not somebody else.
                    if (!beside.Contains(track.Key) && (boxes.Average(r => r.Bottom) >= HolderBottom || OfHolder(boxes, holderAt))) continue;
                    runs.Add((track.Key, run, boxes.Average(r => r.H), false));
                }
            }
            foreach (var run in Runs(holder.Figure.Select(b => ((int)b.TimeMs, b.H)).ToList(), interval, 0, BigHeight360, FullHeight360))
            {
                var figure = holder.Figure.Where(b => b.TimeMs >= run.StartMs && b.TimeMs <= run.EndMs).ToList();
                if (figure.Count == 0) continue;
                // Who it is: the name their tracks carry most in that time.
                var person = video.Where(r => r.PersonId != 0 && r.TimeMs >= run.StartMs && r.TimeMs <= run.EndMs && holder.Tracks.Contains(r.Track))
                    .GroupBy(r => r.PersonId).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
                if (person == 0 && (!unnamed || run.EndMs - run.StartMs < UnnamedMs)) continue;
                var track = figure.GroupBy(b => b.Track).MaxBy(g => g.Count())!.Key;
                runs.Add((track, run with { PersonIds = [person] }, figure.Average(b => b.H), true));
            }
            var kept = new List<(long Track, Moment Run, double Height, bool Holder)>();
            // The one with the camera first (who it is elsewhere at the same time is a wrong guess); then the named
            // before the nameless, the better seen first.
            foreach (var r in runs.OrderByDescending(r => r.Holder).ThenBy(r => r.Run.PersonIds[0] == 0).ThenByDescending(r => r.Run.Score))
                if (r.Run.PersonIds[0] == 0 || !kept.Any(k => k.Run.PersonIds[0] == r.Run.PersonIds[0] && Overlap(k.Run, r.Run) > 0.5 * Math.Min(Length(k.Run), Length(r.Run))))
                    kept.Add(r);
            foreach (var (track, run, height, ofHolder) in kept.OrderBy(k => k.Run.StartMs))
            {
                var person = run.PersonIds[0];
                if (personIds != null && !personIds.Contains(person)) continue;
                var with = kept.Where(k => k.Run.PersonIds[0] != person && k.Run.PersonIds[0] != 0 && Overlap(k.Run, run) > 0.5 * Length(run))
                    .Select(k => k.Run.PersonIds[0]).Distinct().ToList();
                result.Add(new Run360(video.Key, track, person, run.StartMs, run.EndMs, run.Score, with, height, ofHolder));
            }
        }
        return result;

        static int Length(Moment m) => m.EndMs - m.StartMs;
        static int Overlap(Moment a, Moment b) => Math.Max(0, Math.Min(a.EndMs, b.EndMs) - Math.Max(a.StartMs, b.StartMs));
    }

    /// <summary>A box on the map of a 360 video (0..1, across 1 to 0 too) at a moment.</summary>
    public readonly record struct Box360(long Track, long TimeMs, double X, double Y, double W, double H);

    /// <summary>
    /// The one holding the camera through a 360 video: their figure at each analyzed moment (one box, in time order),
    /// and the tracks that are theirs (the analysis follows them on several: the body, the hand on the camera).
    /// </summary>
    public sealed record Holder360(IReadOnlyList<Box360> Figure, IReadOnlySet<long> Tracks)
    {
        public static readonly Holder360 None = new([], new HashSet<long>());
    }

    /// <summary>
    /// Who holds the camera, from the boxes of a video's tracks: the tracks tall on average (HolderHeight). The
    /// tallest one seen the longest is their figure, and so are the tall tracks where it is (the analysis follows
    /// a figure that near twice). A tall track clearly at another place while the figure is seen is somebody else
    /// when it has a face (people around in a cabin: not the holder's), and the holder's hand on the camera when it
    /// has none (theirs, but not their figure). Their figure at a moment is the box of the track seen as a figure
    /// the longest (a track jumps to the hand and back, a second one sits a little beside: the steadiest one tells
    /// where they are).
    /// </summary>
    /// <param name="faced">The tracks a face was seen on.</param>
    public static Holder360 HolderOf(IEnumerable<Box360> boxes, IReadOnlySet<long> faced)
    {
        var tall = boxes.GroupBy(b => b.Track).Where(t => t.Average(b => b.H) >= HolderHeight).ToList();
        if (tall.Count == 0) return Holder360.None;
        var main = tall.MaxBy(t => t.Sum(b => Math.Min(b.H, 0.6)))!;
        var where = main.OrderBy(b => b.TimeMs).ToList();
        var theirs = new HashSet<long> { main.Key };
        var figures = new List<IGrouping<long, Box360>> { main };
        foreach (var track in tall.Where(t => t.Key != main.Key))
        {
            var (moments, same) = SameAt(track, main);
            // Not seen together: against where the figure was nearest in time (the holder stays at their side of the camera).
            var there = moments >= 3 ? same >= Apart : track.Average(b => Same(b, where.MinBy(m => Math.Abs(m.TimeMs - b.TimeMs)))) >= Apart;
            if (!there && moments >= 3 && faced.Contains(track.Key)) continue;
            theirs.Add(track.Key);
            // With a face elsewhere while the figure is not seen: them after a turn of the camera.
            if (there || faced.Contains(track.Key)) figures.Add(track);
        }
        var seen = figures.ToDictionary(t => t.Key, t => t.Count(b => b.H >= FigureHeight));
        var figure = figures.SelectMany(t => t).Where(b => b.H >= FigureHeight).GroupBy(b => b.TimeMs)
            .Select(g => g.MaxBy(b => seen[b.Track])).OrderBy(b => b.TimeMs).ToList();
        return new Holder360(figure, theirs);
    }

    /// <summary>
    /// The boxes of the tracks that are tall on average in these 360 videos (the one holding the camera; in a cabin
    /// everybody around), by video. Of all tracks, also those of nobody named.
    /// </summary>
    private static Dictionary<long, List<Box360>> TallBoxes(Database db, IReadOnlyCollection<long> mediaIds)
    {
        var inSql = mediaIds.Count <= MaxInList;
        var wanted = inSql ? null : mediaIds as IReadOnlySet<long> ?? mediaIds.ToHashSet();
        var p = new DynamicParameters(new { tall = HolderHeight });
        if (inSql) p.Add("mediaIds", mediaIds);
        using var c = db.Open();
        return c.Query<(long MediaId, long Track, long TimeMs, double X, double Y, double W, double H)>($"""
                SELECT tb.media_id, tb.track, tb.time_ms, tb.x, tb.y, tb.w, tb.h
                FROM track_box tb
                JOIN (SELECT media_id, track FROM track_box {(inSql ? "WHERE media_id IN @mediaIds" : "")}
                      GROUP BY media_id, track HAVING AVG(h) >= @tall) t ON t.media_id=tb.media_id AND t.track=tb.track
                """, p)
            .Where(r => wanted == null || wanted.Contains(r.MediaId))
            .GroupBy(r => r.MediaId)
            .ToDictionary(g => g.Key, g => g.Select(r => new Box360(r.Track, r.TimeMs, r.X, r.Y, r.W, r.H)).ToList());
    }

    /// <summary>A part of the one holding the camera, by where it is at each of its moments (HolderFills).</summary>
    private static bool OfHolder(List<Row> boxes, ILookup<long, Box360> holderAt)
    {
        double filled = 0;
        int inside = 0, touching = 0;
        foreach (var r in boxes)
        {
            var box = new Box360(r.Track, r.TimeMs, r.Cx - r.W / 2, r.Bottom - r.H, r.W, r.H);
            var (fov, vfov) = Memories.Follow360.ViewOf(r.W * 360, r.H * 180);
            var view = new Box360(r.Track, r.TimeMs, r.Cx - fov / 720, r.Bottom - r.H / 2 - vfov / 360, fov / 360, vfov / 180);
            double fills = 0, lies = 0;
            var touches = false;
            foreach (var holder in holderAt[r.TimeMs])
            {
                if (holder.Track == r.Track) continue;
                fills = Math.Max(fills, Inside(view, holder));
                lies = Math.Max(lies, Inside(box, holder));
                touches |= Touches(box, holder);
            }
            filled += fills;
            if (lies >= InsidePart) inside++;
            if (touches) touching++;
        }
        return filled / boxes.Count >= HolderFills || 2 * inside >= boxes.Count || 4 * touching >= 3 * boxes.Count;
    }

    /// <summary>
    /// How much two tracks are at the same place at the moments both are seen (how many of them): the part of one
    /// that lies in the other, the bigger of the two ways, on average.
    /// </summary>
    private static (int Moments, double Same) SameAt(IEnumerable<Box360> a, IEnumerable<Box360> b)
    {
        var other = new Dictionary<long, Box360>();
        foreach (var o in b) other.TryAdd(o.TimeMs, o);
        double same = 0;
        var moments = 0;
        foreach (var box in a)
        {
            if (!other.TryGetValue(box.TimeMs, out var o)) continue;
            same += Same(box, o);
            moments++;
        }
        return (moments, moments > 0 ? same / moments : 0);
    }

    private static double Same(Box360 a, Box360 b) => Math.Max(Inside(a, b), Inside(b, a));

    /// <summary>A box beside another one or in it, its middle at the other's height: an arm beside its body.</summary>
    private static bool Touches(Box360 a, Box360 b)
    {
        var middle = a.Y + a.H / 2;
        if (middle < b.Y || middle > b.Y + b.H) return false;
        for (var turn = -1; turn <= 1; turn++)
            if (Math.Min(a.X + a.W, b.X + turn + b.W) - Math.Max(a.X, b.X + turn) >= -TouchGap) return true;
        return false;
    }

    /// <summary>The part of a box's area that lies in another box (the map goes around: across its left and right edge too).</summary>
    internal static double Inside(Box360 a, Box360 b)
    {
        if (a.W <= 0 || a.H <= 0) return 0;
        var high = Math.Max(0, Math.Min(a.Y + a.H, b.Y + b.H) - Math.Max(a.Y, b.Y));
        double wide = 0;
        for (var turn = -1; turn <= 1; turn++)
            wide = Math.Max(wide, Math.Min(a.X + a.W, b.X + turn + b.W) - Math.Max(a.X, b.X + turn));
        return Math.Max(0, wide) * high / (a.W * a.H);
    }

    /// <summary>The paths of the tracks of named people in the videos (of these people; null: of everybody named).</summary>
    /// <param name="unnamed">Also the tracks nobody named (PersonId 0), not those of a hidden person (strangers).</param>
    private static List<Row> Paths(Database db, IReadOnlyCollection<long>? personIds, IReadOnlyCollection<long>? mediaIds, bool unnamed = false)
    {
        if (personIds is { Count: 0 } || mediaIds is { Count: 0 }) return [];
        var inSql = mediaIds is { Count: <= MaxInList };
        var p = new DynamicParameters();
        if (personIds != null) p.Add("personIds", personIds);
        if (inSql) p.Add("mediaIds", mediaIds);
        List<Row> rows;
        using (var c = db.Open())
        {
            // The path of every track that has a name (a person the user named and did not hide).
            rows = c.Query<Row>($"""
                SELECT tb.media_id AS MediaId, tb.track AS Track, tb.time_ms AS TimeMs, tb.h AS H, tb.w AS W, tb.x + tb.w / 2 AS Cx, tb.y + tb.h AS Bottom,
                       nt.person_id AS PersonId, COALESCE(m.duration_ms, 0) AS DurationMs,
                       m.quick_hash AS QuickHash, m.size AS Size, s.kind='local' AS Local, m.rel_path AS RelPath
                FROM track_box tb
                JOIN ({(unnamed
                    ? """
                      SELECT d.track, COALESCE(MIN(d.person_id), 0) AS person_id FROM detection d LEFT JOIN person p ON p.id=d.person_id
                      WHERE d.track IS NOT NULL GROUP BY d.track HAVING COALESCE(MAX(p.hidden), 0)=0
                      """
                    : $"""
                      SELECT d.track, MIN(d.person_id) AS person_id FROM detection d
                      JOIN person p ON p.id=d.person_id AND p.hidden=0
                      WHERE d.track IS NOT NULL {(personIds == null ? "" : "AND d.person_id IN @personIds")} GROUP BY d.track
                      """)}) nt ON nt.track=tb.track
                JOIN media m ON m.id=tb.media_id
                JOIN source s ON s.id=m.source_id
                WHERE m.kind=2 AND m.missing=0 AND s.enabled=1 {(inSql ? "AND tb.media_id IN @mediaIds" : "")}
                ORDER BY tb.media_id, tb.track, tb.time_ms
                """, p).ToList();
        }
        if (mediaIds != null && !inSql)
        {
            var wanted = mediaIds as IReadOnlySet<long> ?? mediaIds.ToHashSet();
            rows.RemoveAll(r => !wanted.Contains(r.MediaId));
        }
        return rows;
    }

    /// <summary>The parts of one person's path where they are big, without a gap, long enough.</summary>
    internal static IEnumerable<Moment> Runs(IReadOnlyList<(int TimeMs, double H)> path, int intervalMs, long personId,
        double bigHeight = BigHeight, double fullHeight = FullHeight)
    {
        // One smaller look between two big ones does not break a moment (a skier crouching in a turn).
        var bigAt = path.Select(p => p.H >= bigHeight).ToArray();
        for (var i = 1; i < bigAt.Length - 1; i++)
            if (!bigAt[i] && bigAt[i - 1] && path[i + 1].H >= bigHeight) bigAt[i] = true;
        var start = -1;
        for (var i = 0; i <= path.Count; i++)
        {
            var big = i < path.Count && bigAt[i] &&
                      (start < 0 || path[i].TimeMs - path[i - 1].TimeMs <= 2 * intervalMs);
            if (big && start < 0) start = i;
            if (big) continue;
            if (start >= 0)
            {
                // Each look stands for the time around it: one look is one interval long.
                var from = path[start].TimeMs - intervalMs / 2;
                var to = path[i - 1].TimeMs + intervalMs / 2;
                if (to - from >= MinMs)
                {
                    var size = path.Skip(start).Take(i - start).Average(p => Math.Min(1, p.H / fullHeight));
                    yield return new Moment(Math.Max(0, from), to, Math.Min(MaxSeconds, (to - from) / 1000.0) * size, [personId]);
                }
            }
            // A big look right after a gap starts a run of its own.
            start = i < path.Count && bigAt[i] ? i : -1;
        }
    }

    private static IEnumerable<Moment> Runs(List<Row> track, int intervalMs) =>
        Runs(track.Select(r => ((int)r.TimeMs, r.H)).ToList(), intervalMs, track[0].PersonId);

    /// <summary>
    /// Moments that overlap (two people at once) are one: worth its best person and a part of the others. A little
    /// before and after is added.
    /// </summary>
    internal static List<Moment> Merge(IEnumerable<Moment> runs, long durationMs)
    {
        var merged = new List<Moment>();
        var parts = new List<List<double>>();
        foreach (var r in runs.OrderBy(r => r.StartMs))
        {
            var start = Math.Max(0, r.StartMs - PadMs);
            var end = durationMs > 0 ? (int)Math.Min(durationMs, r.EndMs + PadMs) : r.EndMs + PadMs;
            if (merged.Count > 0 && start <= merged[^1].EndMs)
            {
                var last = merged[^1];
                parts[^1].Add(r.Score);
                merged[^1] = new Moment(last.StartMs, Math.Max(last.EndMs, end), Worth(parts[^1]),
                    last.PersonIds.Concat(r.PersonIds).Distinct().ToList());
            }
            else
            {
                merged.Add(new Moment(start, end, r.Score, r.PersonIds));
                parts.Add([r.Score]);
            }
        }
        return merged;

        static double Worth(List<double> scores) => scores.Max() + OthersWeight * (scores.Sum() - scores.Max());
    }
}
