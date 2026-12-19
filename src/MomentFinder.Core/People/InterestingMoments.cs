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
    /// The one holding the camera on a stick is at least this tall (part of the sphere's height) on average; where
    /// they are (HolderApart, a part of the turn around) a track this tall is them too.
    /// </summary>
    public const double HolderHeight = 0.3, NearHolderHeight = 0.18, HolderApart = 25 / 360.0;
    /// <summary>
    /// The people analysis of a 360 video looks down to 60 degrees below the horizon (0.83 of the map's height). Who
    /// reaches about there all the time is right under the camera: the one holding it (their legs and skis, or all of
    /// them when the stick is held in front), however tall or wherever around they are. Somebody standing a few
    /// metres away reaches about 0.75 (measured on three ski rides).
    /// </summary>
    public const double HolderBottom = 0.79;
    /// <summary>
    /// Two tracks of one video look this much alike: the same person (measured on two ski rides: the other tracks of
    /// the one with the camera 0.63 to 0.98, the others at most 0.55).
    /// </summary>
    private const double SameLook = 0.6;

    /// <summary>Somebody without a name is followed in a 360 video when seen at least this long (one of the group, not a passer-by).</summary>
    public const int UnnamedMs = 5000;

    private sealed class Row
    {
        public long MediaId { get; init; }
        public long Track { get; init; }
        public long TimeMs { get; init; }
        public double H { get; init; }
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
    /// <param name="Holder">
    /// The one holding the camera (on a stick): very tall, right under the camera, or tall where the tallest one is
    /// all the time or looking like them.
    /// </param>
    public sealed record Run360(long MediaId, long Track, long PersonId, int StartMs, int EndMs, double Score, IReadOnlyList<long> With, double Height,
        bool Holder = false)
    {
        public int LengthMs => EndMs - StartMs;
    }

    /// <summary>
    /// The runs of named people in 360 videos, each person by themself (a view follows one person; the others come
    /// into the picture when they are near). When the matching put one person on two tracks at once, the better
    /// seen one is kept.
    /// </summary>
    /// <param name="unnamed">
    /// Also people nobody named yet (PersonId 0), seen for a while (UnnamedMs): somebody passing by is not followed.
    /// </param>
    public static List<Run360> Runs360(Database db, IReadOnlyCollection<long>? personIds, IReadOnlyCollection<long> mediaIds, bool unnamed = false)
    {
        var result = new List<Run360>();
        foreach (var video in Paths(db, null, mediaIds, unnamed).GroupBy(r => r.MediaId))
        {
            var interval = PeopleAnalyzer.FrameIntervalMs(video.First().DurationMs);
            var runs = new List<(long Track, Moment Run)>();
            var heights = new Dictionary<(long, int), double>();
            var places = new Dictionary<(long, int), double>();
            var bottoms = new Dictionary<(long, int), double>();
            // The one holding the camera: the track that is the tallest the longest, where it is (a direction around:
            // the stick holds the camera to them, so they stay about there); the analysis may follow them on two
            // tracks (when it lost them for a moment), each tall.
            var tallest = video.GroupBy(r => r.Track).MaxBy(t => t.Sum(r => Math.Min(r.H, 0.6)))!;
            var holderAt = Around(tallest.Select(r => r.Cx));
            var holderTall = tallest.Average(r => r.H) >= HolderHeight;
            // Their other tracks look like them (the same clothes, the same face), wherever they are.
            var looks = holderTall ? Looks(db, video.Key) : [];
            var holderLooks = looks.Where(l => l.Key.Track == tallest.Key).ToDictionary(l => l.Key.Kind, l => l.Value);
            bool LooksLikeHolder(long track) => looks.Any(l => l.Key.Track == track && holderLooks.TryGetValue(l.Key.Kind, out var h) &&
                                                               System.Numerics.Tensors.TensorPrimitives.Dot<float>(l.Value, h) >= SameLook);
            foreach (var track in video.GroupBy(r => r.Track))
            {
                var path = track.Select(r => (TimeMs: (int)r.TimeMs, r.H)).ToList();
                foreach (var run in Runs(path, interval, track.First().PersonId, BigHeight360, FullHeight360))
                {
                    if (track.First().PersonId == 0 && run.EndMs - run.StartMs < UnnamedMs) continue;
                    runs.Add((track.Key, run));
                    heights[(track.Key, run.StartMs)] = path.Where(p => p.TimeMs >= run.StartMs && p.TimeMs <= run.EndMs).Select(p => p.H).DefaultIfEmpty(0).Average();
                    places[(track.Key, run.StartMs)] = Around(track.Where(r => r.TimeMs >= run.StartMs && r.TimeMs <= run.EndMs).Select(r => r.Cx));
                    bottoms[(track.Key, run.StartMs)] = track.Where(r => r.TimeMs >= run.StartMs && r.TimeMs <= run.EndMs).Select(r => r.Bottom).DefaultIfEmpty(0).Average();
                }
            }
            var kept = new List<(long Track, Moment Run)>();
            foreach (var r in runs.OrderByDescending(r => r.Run.Score))
                if (r.Run.PersonIds[0] == 0 || !kept.Any(k => k.Run.PersonIds[0] == r.Run.PersonIds[0] && Overlap(k.Run, r.Run) > 0.5 * Math.Min(Length(k.Run), Length(r.Run))))
                    kept.Add(r);
            foreach (var (track, run) in kept.OrderBy(k => k.Run.StartMs))
            {
                var person = run.PersonIds[0];
                if (personIds != null && !personIds.Contains(person)) continue;
                var with = kept.Where(k => k.Run.PersonIds[0] != person && k.Run.PersonIds[0] != 0 && Overlap(k.Run, run) > 0.5 * Length(run))
                    .Select(k => k.Run.PersonIds[0]).Distinct().ToList();
                var height = heights[(track, run.StartMs)];
                var holder = height >= HolderHeight || track == tallest.Key && holderTall || bottoms[(track, run.StartMs)] >= HolderBottom ||
                             holderTall && height >= NearHolderHeight && (Apart(places[(track, run.StartMs)], holderAt) <= HolderApart || LooksLikeHolder(track));
                result.Add(new Run360(video.Key, track, person, run.StartMs, run.EndMs, run.Score, with, height, holder));
            }
        }
        return result;

        static int Length(Moment m) => m.EndMs - m.StartMs;
        // How each track of a video looks: the average of its faces, of its figures (normalized).
        static Dictionary<(long Track, int Kind), float[]> Looks(Database db, long mediaId)
        {
            using var c = db.Open();
            var sums = new Dictionary<(long, int), float[]>();
            foreach (var (track, kind, blob) in c.Query<(long, int, byte[])>(
                         "SELECT track, kind, embedding FROM detection WHERE media_id=@mediaId AND track IS NOT NULL AND embedding IS NOT NULL", new { mediaId }))
            {
                if (blob.Length < 16) continue;
                var e = PeopleRepository.FromBlob(blob);
                if (!sums.TryGetValue((track, kind), out var sum)) sums[(track, kind)] = sum = new float[e.Length];
                if (sum.Length == e.Length) System.Numerics.Tensors.TensorPrimitives.Add(sum, e, sum);
            }
            foreach (var v in sums.Values)
            {
                var norm = System.Numerics.Tensors.TensorPrimitives.Norm<float>(v);
                if (norm > 0) System.Numerics.Tensors.TensorPrimitives.Divide(v, norm, v);
            }
            return sums;
        }
        // The middle of directions around (0..1, across 1 to 0 too), and how far apart two are (a part of the turn).
        static double Around(IEnumerable<double> places)
        {
            double sin = 0, cos = 0;
            foreach (var p in places)
            {
                sin += Math.Sin(p * 2 * Math.PI);
                cos += Math.Cos(p * 2 * Math.PI);
            }
            return (Math.Atan2(sin, cos) / (2 * Math.PI) + 1) % 1;
        }
        static double Apart(double a, double b) => Math.Min(Math.Abs(a - b), 1 - Math.Abs(a - b));
        static int Overlap(Moment a, Moment b) => Math.Max(0, Math.Min(a.EndMs, b.EndMs) - Math.Max(a.StartMs, b.StartMs));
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
                SELECT tb.media_id AS MediaId, tb.track AS Track, tb.time_ms AS TimeMs, tb.h AS H, tb.x + tb.w / 2 AS Cx, tb.y + tb.h AS Bottom,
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
