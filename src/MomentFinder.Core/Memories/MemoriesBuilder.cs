using System.Numerics.Tensors;
using MomentFinder.Analysis;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.People;
using MomentFinder.Vectors;

namespace MomentFinder.Memories;

/// <summary>
/// Puts together what to show for a choice of people, place and years from what the library knows already (nothing
/// is read again): the photos they are on, and the moments of the videos where they are big for a few seconds
/// (InterestingMoments). When not everything fits the asked length, the best is taken and spread over the days,
/// months and years, so one afternoon of a hundred photos does not take the place of the rest of the year.
/// Only people the library is sure about count (named by the user or matched), not the guesses with a question mark.
/// With nobody chosen (a folder of a trip) the videos nobody named is in give one calm cut each, and when only
/// the best is asked for, of photos that look alike (a series of the same view) the best one stays. Both need
/// what the search knows about the pictures (scenes); without it the middle of such a video plays and all photos stay.
/// </summary>
public sealed class MemoriesBuilder(MediaRepository repo, PeopleRepository people, IVectorIndex? scenes = null)
{
    /// <summary>A video nobody named is in (the view from the top): more than a plain photo, less than people.</summary>
    private const double PlainVideoWorth = 0.35;
    /// <summary>
    /// Photos taken at most this long after each other are one series when they look this much alike. Measured on
    /// real trip folders: pairs at 0.93 and above within three minutes were all the same people at the same spot
    /// in another pose; between 0.90 and 0.93 some were different people in the same water.
    /// </summary>
    private const long SeriesGapMs = 3 * 60_000;
    private const double SeriesAlike = 0.93;
    /// <summary>The same picture taken again later that day (measured: a reframed copy is 0.97 to 0.99, two different ski slopes up to 0.95).</summary>
    private const double SameAlike = 0.97;
    /// <summary>How many kept photos of the day a photo is compared with.</summary>
    private const int LookBack = 40;

    /// <summary>A photo nobody named is on (a landscape of the trip).</summary>
    private const double PlainPhotoWorth = 0.2;
    /// <summary>A face this tall in the picture (or taller) counts fully.</summary>
    private const double FullFaceHeight = 0.25;
    /// <summary>A figure without a clear face: this tall counts fully, and still less than a face.</summary>
    private const double FullBodyHeight = 0.6;
    /// <summary>Another wanted person on the same photo adds this part of their own worth.</summary>
    private const double OthersWeight = 0.2;

    /// <summary>
    /// Each shot already taken makes the next one from the same video, hour, day, month and year worth this much
    /// less: the choice spreads over a year, over the days of a trip, over one day, and over the videos.
    /// </summary>
    private const double VideoDecay = 0.7, HourDecay = 0.85, DayDecay = 0.6, MonthDecay = 0.85, YearDecay = 0.93;
    /// <summary>The same person followed through the same 360 video again (another piece of a long run).</summary>
    private const double TrackDecay = 0.6;
    /// <summary>
    /// Each shot taken of a named person makes their next ones worth this much less: everybody gets a fair part, and
    /// who is on more of the photos and videos still has more of it.
    /// </summary>
    private const double PersonDecay = 0.85;
    /// <summary>The same time of the same video again (another person followed in a 360 video): the same moment twice.</summary>
    private const double SameTimeFactor = 0.25;

    public MemoriesPlan Build(MemoriesOptions o, int seed = 0)
    {
        var persons = o.PersonIds.Distinct().ToList();
        var maxMs = Math.Max(1, o.MomentSeconds) * 1000;
        var minMs = Math.Clamp(o.MinMomentSeconds, 1, Math.Max(1, o.MomentSeconds)) * 1000;
        var filter = new MediaFilter
        {
            SourceId = o.SourceId,
            Folder = o.SourceId == null ? null : o.Folder,
            Folders = o.Folders,
            Kind = o.Show switch { MemoriesShow.Photos => MediaKind.Photo, MemoriesShow.Videos => MediaKind.Video, _ => null },
            From = o.FromYear is { } from ? Ms(from) : null,
            To = o.ToYear is { } to ? Ms(to + 1) : null,
            PersonIds = o.Together ? persons : [],
            AnyPersonIds = o.Together ? [] : persons,
        };
        var items = repo.Query(filter);
        // The 360 videos here the people analysis has not looked at: said, as nobody can be followed in them yet.
        var here360 = (persons.Count == 0 ? items : repo.Query(filter with { PersonIds = [], AnyPersonIds = [], Kind = MediaKind.Video }))
            .Where(i => i.IsVideo && Fisheye360.IsDualFisheye(i.RelPath)).Select(i => i.Id).Distinct().ToList();
        var notLooked = here360.Count == 0 ? [] : repo.NotLookedForPeople(here360, Indexer.PeopleVersion);
        var nameless = 0;
        // 360 photos need the view that looks around: not in Memories yet. A 360 video gets a view that follows the people.
        var flat = items.Where(i => i.IsVideo || !Fisheye360.IsDualFisheye(i.RelPath)).ToList();
        var leftOut = items.Count - flat.Count;
        flat = OnePerFile(flat);
        // A 360 video only in the cloud (without its playing copy) is downloaded whole for a video made of it: only
        // when that was asked for.
        var unready = 0;
        if (!o.Prepare360)
        {
            var ready = flat.Where(i => !(i.IsVideo && Fisheye360.IsDualFisheye(i.RelPath)) || Ready360(i)).ToList();
            unready = flat.Count - ready.Count;
            flat = ready;
        }

        var shots = new List<Shot>();
        var alike = 0;
        var photos = flat.Where(i => !i.IsVideo).ToList();
        if (photos.Count > 0)
        {
            var wanted = photos.Select(p => p.Id).ToHashSet();
            var looks = people.PhotoLooks(persons.Count > 0 ? persons : null)
                .Where(l => wanted.Contains(l.MediaId)).ToLookup(l => l.MediaId);
            var photoShots = photos.Select(photo => new Shot(photo, 0, o.PhotoSeconds * 1000, PhotoWorth(looks[photo.Id]), ShotKind.Photo)).ToList();
            // Only the best is asked for: a series of the same view gives its best one.
            if (o.Length != MemoriesLength.Everything && scenes is { } index)
            {
                var all = photoShots.Count;
                photoShots = OneOfEachView(photoShots, id => index.RowsOf(id).FirstOrDefault()?.Vector);
                alike = all - photoShots.Count;
            }
            shots.AddRange(photoShots);
        }
        var videos = flat.Where(i => i.IsVideo && !Fisheye360.IsDualFisheye(i.RelPath)).ToDictionary(i => i.Id);
        var videos360 = flat.Where(i => i.IsVideo && Fisheye360.IsDualFisheye(i.RelPath)).ToDictionary(i => i.Id);
        // Nobody chosen: everybody in them, also those nobody named yet (the named ones first).
        var runs360 = videos360.Count == 0 ? [] : InterestingMoments.Runs360(repo.Db, persons.Count > 0 ? persons : null, videos360.Keys.ToHashSet(),
            unnamed: persons.Count == 0);
        nameless = runs360.Where(r => r.PersonId == 0).Select(r => r.MediaId).Distinct()
            .Count(id => runs360.All(r => r.MediaId != id || r.PersonId == 0));
        // A trip (nobody chosen): what the camera's motion sensors tell about each ride (its original on this computer).
        var rides = persons.Count == 0
            ? videos360.Values.Select(v => (v.Id, Ride: Ride360.Of(v))).Where(r => r.Ride != null).ToDictionary(r => r.Id, r => r.Ride!)
            : [];
        double RideFactor(long id, int start, int end) => rides.TryGetValue(id, out var ride) ? ride.Factor(start, end) : 1;
        // A 360 video nobody but the one with the camera is followed in (the people not looked for yet, or nobody
        // there): a view ahead, where the camera went, where the ride is hardest (or its middle).
        if (persons.Count == 0)
        {
            var followed = runs360.Where(r => !IsHolder(r)).Select(r => r.MediaId).ToHashSet();
            foreach (var video in videos360.Values.Where(v => !followed.Contains(v.Id)))
            {
                var length = PlainLength(video.Id, minMs, maxMs);
                var hardest = rides.TryGetValue(video.Id, out var ride) ? ride.Hardest(length, video.DurationMs ?? 0) : -1;
                var middle = hardest >= 0 ? hardest + length / 2 : (int)((video.DurationMs ?? 0) / 2);
                var (start, end) = Fit(middle, middle, video.DurationMs ?? 0, length, length);
                if (end > start) shots.Add(new Shot(video, start, end, PlainVideoWorth * RideFactor(video.Id, start, end), ShotKind.Video));
            }
        }
        var runsOf = runs360.Where(run => !o.Together || persons.All(p => p == run.PersonId || run.With.Contains(p))).ToLookup(r => r.MediaId);
        foreach (var video in runsOf)
            // Through the video from one person to another, as long as each scene may be: the best of them are taken.
            // The one holding the camera is there all the time: scenes of their own, which give way to the others'
            // (OnePerMoment) and of which only their part is taken (Fill).
            foreach (var holder in new[] { false, true })
            {
                if (holder && o.HolderPart <= 0) continue;
                foreach (var (run, sceneStart, sceneEnd) in Follow(video.Where(r => IsHolder(r) == holder).ToList(), minMs, maxMs))
                {
                    var (start, end) = Fit(sceneStart, sceneEnd, videos360[video.Key].DurationMs ?? 0, minMs, maxMs);
                    shots.Add(new Shot(videos360[video.Key], start, end, Run360Worth(run) * RideFactor(video.Key, start, end), ShotKind.Video)
                    {
                        Track = run.Track,
                        PersonIds = run.PersonId == 0 ? [] : [run.PersonId],
                        Holder = holder,
                    });
                }
            }
        // The jumps: a scene of their own, the jump a little after its middle, the view on the one who is biggest
        // there then (the one jumping with the camera), or ahead.
        foreach (var (id, ride) in rides)
            foreach (var jump in ride.Jumps)
            {
                var length = Varied(id, jump.TakeOffMs, minMs, maxMs);
                var (start, end) = Fit(jump.TakeOffMs - length * 3 / 5, jump.TakeOffMs - length * 3 / 5 + length, videos360[id].DurationMs ?? 0, length, length);
                var who = runsOf[id].Where(r => r.StartMs <= jump.TakeOffMs && r.EndMs >= jump.TakeOffMs).MaxBy(r => r.Height);
                shots.Add(new Shot(videos360[id], start, end, JumpWorth(jump), ShotKind.Video)
                {
                    Track = who?.Track,
                    PersonIds = who is { PersonId: not 0 } ? [who.PersonId] : [],
                    AirMs = jump.AirMs,
                });
            }
        if (videos.Count > 0)
        {
            var found = InterestingMoments.Find(repo.Db, persons.Count > 0 ? persons : null, videos.Keys.ToHashSet());
            foreach (var video in found)
                foreach (var moment in video.Moments)
                {
                    if (o.Together && !persons.All(moment.PersonIds.Contains)) continue;
                    var (least, most) = MomentLengths(video.MediaId, moment.StartMs, minMs, maxMs);
                    var (start, end) = Fit(moment.StartMs, moment.EndMs, videos[video.MediaId].DurationMs ?? 0, least, most);
                    shots.Add(new Shot(videos[video.MediaId], start, end, MomentWorth(moment), ShotKind.Video));
                }
            // Nobody chosen: a video without anybody named (the view, the place) is there with one cut.
            if (persons.Count == 0)
            {
                var withPeople = found.Select(v => v.MediaId).ToHashSet();
                foreach (var video in videos.Values.Where(v => !withPeople.Contains(v.Id)))
                {
                    var (start, end) = CalmCut(video.DurationMs ?? 0, scenes?.RowsOf(video.Id) ?? [], PlainLength(video.Id, minMs, maxMs));
                    if (end > start) shots.Add(new Shot(video, start, end, PlainVideoWorth, ShotKind.Video));
                }
            }
        }

        var chosen = Choose(shots, o, seed);
        return new MemoriesPlan(chosen, chosen.Sum(s => (long)s.LengthMs), leftOut, alike, unready, notLooked.Count, nameless);
    }

    /// <summary>
    /// A length between fromMs and toMs (half seconds) that differs from shot to shot but is always the same for the
    /// same place of the same video: scenes all of one length feel like a machine cut them, and a plan made again
    /// must not change (nor the views of 360 videos made for it).
    /// </summary>
    internal static int Varied(long mediaId, int startMs, int fromMs, int toMs)
    {
        if (toMs <= fromMs) return fromMs;
        // SplitMix64 of the place: the same everywhere (string hashes differ from run to run).
        var z = (ulong)mediaId * 0x9E3779B97F4A7C15UL + (ulong)startMs + 0x632BE59BD9B4E019UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        var steps = (toMs - fromMs) / 500;
        return fromMs + (int)(z % (ulong)(steps + 1)) * 500;
    }

    /// <summary>A video nobody named is in (the view, the place): from the shortest a scene may be to two thirds of the way to the longest.</summary>
    internal static int PlainLength(long mediaId, int minMs, int maxMs) => Varied(mediaId, -1, minMs, minMs + (maxMs - minMs) * 2 / 3);

    /// <summary>
    /// How long a moment of people plays: its own length when that is between these two. A short one is made a little
    /// longer than the shortest (not all of them to the same), a long one is cut to somewhere in the upper half.
    /// </summary>
    internal static (int Least, int Most) MomentLengths(long mediaId, int startMs, int minMs, int maxMs) =>
        (Varied(mediaId, startMs, minMs, minMs + (maxMs - minMs) / 3), Varied(mediaId, startMs + 1, (minMs + maxMs) / 2, maxMs));

    /// <summary>A 360 video can be cut now: its original is on this computer, or its playing copy.</summary>
    private static bool Ready360(MediaItem item) =>
        Cloud.MediaFiles.LocalNow(item) is { } path && File.Exists(path) || Proxy360.Ready(item) != null;

    /// <summary>
    /// A person in a 360 video: worth a little less than a moment of a video made of them (the camera was not
    /// pointed at them), more the bigger they are; the one holding the camera (big all the time) is not worth more.
    /// </summary>
    internal static double Run360Worth(InterestingMoments.Run360 run)
    {
        var seconds = Math.Clamp(run.LengthMs / 1000.0, 1, 30);
        var worth = 0.45 + 0.4 * Math.Min(1, run.Score / seconds);
        // Somebody without a name after the named ones.
        return run.PersonId == 0 ? worth * 0.85 : worth;
    }


    /// <summary>A jump is worth more than most scenes of people, the more the longer it flies.</summary>
    internal static double JumpWorth(Jump jump) => 0.8 + 0.2 * Math.Min(1, jump.AirMs / 1000.0);

    /// <summary>The one holding the camera, in the hand or on a stick (InterestingMoments.Run360.Holder).</summary>
    internal static bool IsHolder(InterestingMoments.Run360 run) => run.Holder || run.Height >= InterestingMoments.HolderHeight;

    /// <summary>
    /// Each second of a video once: of shots that show the same seconds (two people followed through the same part
    /// of a 360 video), the one most worth keeps them, and the other keeps only its own seconds when they are
    /// enough for a shot. The one holding the camera gives way to everybody else, whatever they are worth: they
    /// are shown where nobody else is. In time order.
    /// </summary>
    internal static List<Shot> OnePerMoment(List<Shot> shots, int least = 3000)
    {
        var kept = new List<Shot>();
        foreach (var video in shots.Where(s => s.IsVideo).GroupBy(s => s.Item.Id))
        {
            var taken = new List<Shot>();
            foreach (var shot in video.OrderBy(s => s.Holder).ThenByDescending(s => s.Worth).ThenBy(s => s.StartMs))
            {
                // The longest part of it no other shot shows.
                var free = new List<(int Start, int End)> { (shot.StartMs, shot.EndMs) };
                foreach (var t in taken)
                    free = free.SelectMany(f => t.EndMs <= f.Start || t.StartMs >= f.End ? [f]
                        : new[] { (f.Start, Math.Min(f.End, t.StartMs)), (Math.Max(f.Start, t.EndMs), f.End) }.Where(p => p.Item2 > p.Item1)).ToList();
                var longest = free.OrderByDescending(f => f.End - f.Start).FirstOrDefault();
                if (longest.End - longest.Start >= Math.Min(least, shot.LengthMs))
                    taken.Add(longest == (shot.StartMs, shot.EndMs) ? shot : shot with { StartMs = longest.Start, EndMs = longest.End });
            }
            kept.AddRange(taken);
        }
        return shots.Where(s => !s.IsVideo).Concat(kept)
            .OrderBy(s => s.Item.TakenAt).ThenBy(s => s.Item.Id).ThenBy(s => s.StartMs).ToList();
    }

    /// <summary>A person followed again in the same 360 video is worth this much less each time; right after their own scene less again.</summary>
    private const double FollowedAgain = 0.75, RightAgain = 0.7;
    /// <summary>
    /// Worth less than this part of what they were, a person is not followed in that video any more: at most twice
    /// in a row, four times in all (the view goes on to somebody else, or the video ends there).
    /// </summary>
    private const double LeastAgain = 0.4;

    /// <summary>
    /// The scenes of one 360 video, the way a camera operator would choose whom to follow: from its first person
    /// seen to its last, each scene the one most worth following from there on, a person already followed worth less
    /// (the more so right after their own scene), so the view goes from one to another while several are around
    /// instead of staying on the longest seen. Each scene is as long as it may be (Varied) or as the person is
    /// still there; nobody there for long enough: on to where somebody comes. Each person a fair part: the one seen
    /// all the time is not followed scene after scene (LeastAgain), and two tracks of one named person are one
    /// person. The one holding the camera is not among them: their scenes are laid out by themselves (Build).
    /// </summary>
    internal static List<(InterestingMoments.Run360 Run, int Start, int End)> Follow(IReadOnlyList<InterestingMoments.Run360> runs, int minMs, int maxMs)
    {
        var scenes = new List<(InterestingMoments.Run360, int, int)>();
        if (runs.Count == 0) return scenes;
        var followed = new Dictionary<(long, long), int>();
        (long, long)? last = null;
        static (long Person, long Track) Who(InterestingMoments.Run360 r) => r.PersonId != 0 ? (r.PersonId, 0) : (0, r.Track);
        double Again(InterestingMoments.Run360 r) => Math.Pow(FollowedAgain, followed.GetValueOrDefault(Who(r))) * (Who(r) == last ? RightAgain : 1);
        var at = runs.Min(r => r.StartMs);
        var end = runs.Max(r => r.EndMs);
        while (at < end)
        {
            // Who can be followed from here (or from a moment later) for a while: most of a scene, or of all they
            // are seen when that is shorter.
            bool Enough(InterestingMoments.Run360 r, int t) => r.EndMs - Math.Max(t, r.StartMs) >= Math.Max(2000, 0.75 * Math.Min(minMs, r.LengthMs));
            var here = runs.Where(r => r.StartMs <= at + 500 && Enough(r, at) && Again(r) >= LeastAgain).ToList();
            if (here.Count == 0)
            {
                at = runs.Where(r => r.StartMs > at && Again(r) >= LeastAgain).Select(r => r.StartMs).DefaultIfEmpty(end).Min();
                continue;
            }
            double Worth(InterestingMoments.Run360 r) => Run360Worth(r) * Again(r);
            var best = here.MaxBy(Worth)!;
            var worth = Worth(best);
            var from = Math.Max(at, best.StartMs);
            var to = Math.Min(best.EndMs, from + Varied(best.MediaId, from, minMs, maxMs));
            // Somebody more worth following comes during the scene: it ends there, once it has been long enough.
            foreach (var r in runs.Where(r => r.StartMs > from && r.StartMs < to && Worth(r) > worth))
            {
                var cut = Math.Max(from + minMs, r.StartMs);
                if (cut < to && Enough(r, cut)) to = cut;
            }
            // Never shorter than a scene: the view stays where the person went (the end of the video cuts it, Fit).
            to = Math.Max(to, from + minMs);
            scenes.Add((best, from, to));
            followed[Who(best)] = followed.GetValueOrDefault(Who(best)) + 1;
            last = Who(best);
            at = to;
        }
        return scenes;
    }

    /// <summary>
    /// A part of a video as long as a scene may be: its middle when longer than maxMs, more of the video around it
    /// (as much before as after, within the video) when shorter than minMs.
    /// </summary>
    internal static (int Start, int End) Fit(int start, int end, long durationMs, int minMs, int maxMs)
    {
        (start, end) = Middle(start, end, maxMs);
        var missing = minMs - (end - start);
        if (missing <= 0) return (start, end);
        var length = durationMs > 0 ? (int)Math.Min(durationMs, Math.Min(minMs, maxMs)) : Math.Min(minMs, maxMs);
        var from = Math.Max(0, start - missing / 2);
        if (durationMs > 0) from = (int)Math.Min(from, durationMs - length);
        return (Math.Max(0, from), Math.Max(0, from) + length);
    }

    private static long Ms(int year) => new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>A file that is in the library twice (a folder and its copy in the cloud) is shown once, from this computer.</summary>
    private static List<MediaItem> OnePerFile(List<MediaItem> items) =>
        items.GroupBy(i => i.QuickHash is { } hash ? $"{hash}/{i.Size}" : $"id/{i.Id}")
            .Select(g => g.OrderBy(i => i.SourceRemote != null).ThenBy(i => i.Id).First()).ToList();

    /// <summary>
    /// How much a photo is worth by the named people on it: a clear, big face counts most, a figure without a face
    /// less; more of the wanted people together add a little.
    /// </summary>
    internal static double PhotoWorth(IEnumerable<PhotoLook> looks)
    {
        var perPerson = looks.GroupBy(l => l.PersonId).Select(g => g.Max(LookWorth)).OrderDescending().ToList();
        if (perPerson.Count == 0) return PlainPhotoWorth;
        return Math.Min(1, perPerson[0] + OthersWeight * perPerson.Skip(1).Sum());

        static double LookWorth(PhotoLook l) => l.Kind == DetectionKind.Face
            ? 0.4 + 0.6 * Math.Clamp(l.Quality, 0, 1) * (0.5 + 0.5 * Math.Min(1, l.H / FullFaceHeight))
            : 0.15 + 0.25 * Math.Min(1, l.H / FullBodyHeight);
    }

    /// <summary>A moment of a video is worth more than most photos, the more the bigger the people are in it.</summary>
    internal static double MomentWorth(Moment m)
    {
        // The score is seconds times size (InterestingMoments): the size is taken back out of it.
        var seconds = Math.Clamp((m.EndMs - m.StartMs) / 1000.0, 1, 30);
        return 0.5 + 0.5 * Math.Min(1, m.Score / seconds);
    }

    /// <summary>The middle of a moment that is longer than what one shot may take.</summary>
    internal static (int Start, int End) Middle(int start, int end, int maxMs)
    {
        if (maxMs <= 0 || end - start <= maxMs) return (start, end);
        var from = start + (end - start - maxMs) / 2;
        return (from, from + maxMs);
    }

    /// <summary>
    /// Of photos that look alike the best one: a series taken within minutes (the same view framed again, a burst),
    /// or the same picture taken once more later that day. vectorOf gives what the search knows about a photo
    /// (normalized); a photo it does not know yet stays.
    /// </summary>
    internal static List<Shot> OneOfEachView(IReadOnlyList<Shot> photos, Func<long, float[]?> vectorOf)
    {
        var kept = new List<(Shot Shot, float[]? Vector)>();
        foreach (var shot in photos.OrderBy(s => s.Item.TakenAt).ThenBy(s => s.Item.Id))
        {
            var vector = vectorOf(shot.Item.Id);
            var same = -1;
            if (vector != null)
                for (var i = kept.Count - 1; i >= 0 && i >= kept.Count - LookBack; i--)
                {
                    var (other, known) = kept[i];
                    if (other.Item.Taken.Date != shot.Item.Taken.Date) break;
                    if (known == null || known.Length != vector.Length) continue;
                    var alike = TensorPrimitives.Dot<float>(vector, known);
                    if (alike >= SameAlike || alike >= SeriesAlike && shot.Item.TakenAt - other.Item.TakenAt <= SeriesGapMs)
                    {
                        same = i;
                        break;
                    }
                }
            if (same < 0) kept.Add((shot, vector));
            // The better one of the two stands for the view (at its place in the series).
            else if (shot.Worth > kept[same].Shot.Worth) kept[same] = (shot, vector);
        }
        return kept.Select(k => k.Shot).ToList();
    }

    /// <summary>
    /// The part of a video without named people that shows it best: around the frame most like all its frames
    /// (not the ground at the start, not the swing away at the end). frames: what the search knows about it.
    /// </summary>
    internal static (int Start, int End) CalmCut(long durationMs, IReadOnlyList<VectorRow> frames, int maxMs)
    {
        if (durationMs <= 0) return (0, 0);
        if (durationMs <= maxMs) return (0, (int)durationMs);
        var middle = durationMs / 2;
        if (frames.Count >= 3)
        {
            var dimension = frames[0].Vector.Length;
            var mean = new float[dimension];
            foreach (var f in frames.Where(f => f.Vector.Length == dimension)) TensorPrimitives.Add(mean, f.Vector, mean);
            middle = frames.Where(f => f.Vector.Length == dimension).MaxBy(f => TensorPrimitives.Dot<float>(f.Vector, mean))!.TimeMs;
        }
        var start = Math.Clamp(middle - maxMs / 2, 0, durationMs - maxMs);
        return ((int)start, (int)start + maxMs);
    }

    /// <summary>What fits the asked length, in the asked order.</summary>
    internal static List<Shot> Choose(IReadOnlyList<Shot> all, MemoriesOptions o, int seed)
    {
        var inTime = OnePerMoment(all.OrderBy(s => s.Item.TakenAt).ThenBy(s => s.Item.Id).ThenBy(s => s.StartMs).ToList(),
            Math.Min(o.MinMomentSeconds, o.MomentSeconds) * 1000);
        var chosen = o.Length switch
        {
            MemoriesLength.PerYear => inTime.GroupBy(s => s.Item.Taken.Year).SelectMany(year => Fill(year.ToList(), o.PerYearMinutes * 60_000L, o.HolderPart)).ToList(),
            MemoriesLength.InTotal => Fill(inTime, o.TotalMinutes * 60_000L, o.HolderPart),
            // Everything, but of the one holding the camera still only their part.
            _ => Fill(inTime, long.MaxValue, o.HolderPart),
        };
        switch (o.Order)
        {
            case MemoriesOrder.NewestFirst:
                // The moments of one video stay in their own order.
                return chosen.OrderByDescending(s => s.Item.TakenAt).ThenByDescending(s => s.Item.Id).ThenBy(s => s.StartMs).ToList();
            case MemoriesOrder.Shuffle:
                var random = new Random(seed);
                var mixed = chosen.ToArray();
                random.Shuffle(mixed);
                return mixed.ToList();
            default:
                return chosen;
        }
    }

    /// <summary>
    /// The shots that fit the length, the one holding a 360 camera in their part of it: about holderPart percent
    /// of the 360 scenes are views of them (the best of them, spread), whatever they would be worth against the
    /// others: they are in every moment of every 360 video, so their worth cannot say how much of them is right.
    /// With nobody else in the 360 videos they are that part of what the length takes of them.
    /// </summary>
    internal static List<Shot> Fill(List<Shot> shots, long budgetMs, int holderPart)
    {
        var holder = shots.Where(s => s.Holder).ToList();
        if (holder.Count == 0) return Fill(shots, budgetMs);
        var rest = shots.Where(s => !s.Holder).ToList();
        var part = Math.Clamp(holderPart, 0, 100) / 100.0;
        if (part <= 0) return Fill(rest, budgetMs);
        static long Length(IEnumerable<Shot> of) => of.Sum(s => (long)s.LengthMs);
        // What it would be without them tells how much of it is 360 scenes.
        var around = Length(Fill(rest, budgetMs).Where(s => s.Is360));
        var room = part * (around > 0 ? around : Math.Min(Length(holder), budgetMs));
        var theirs = Fill(holder, (long)room);
        var taken = theirs.Concat(Fill(rest, budgetMs - Length(theirs))).ToHashSet<Shot>(ReferenceEqualityComparer.Instance);
        return shots.Where(taken.Contains).ToList();
    }

    /// <summary>
    /// The shots (in time order) that fit the length: the most worth first, each one taken making the others near
    /// it in time (and of the same video) worth less, so the choice spreads. Returned in time order.
    /// </summary>
    internal static List<Shot> Fill(List<Shot> shots, long budgetMs)
    {
        if (shots.Sum(s => (long)s.LengthMs) <= budgetMs) return shots;
        var n = shots.Count;
        var video = new int[n];
        var track = new int[n];
        var tracks = new Dictionary<long, int>();
        var hour = new int[n];
        var day = new int[n];
        var month = new int[n];
        var year = new int[n];
        var videos = new Dictionary<long, int>();
        var hours = new Dictionary<long, int>();
        var days = new Dictionary<long, int>();
        var months = new Dictionary<long, int>();
        var years = new Dictionary<long, int>();
        for (var i = 0; i < n; i++)
        {
            var taken = shots[i].Item.Taken;
            video[i] = Index(videos, shots[i].Item.Id);
            track[i] = shots[i].Track is { } t ? Index(tracks, t) : -1;
            hour[i] = Index(hours, (taken.Year * 400L + taken.DayOfYear) * 24 + taken.Hour);
            day[i] = Index(days, taken.Year * 400 + taken.DayOfYear);
            month[i] = Index(months, taken.Year * 12 + taken.Month);
            year[i] = Index(years, taken.Year);
        }
        var videoFactor = Enumerable.Repeat(1.0, videos.Count).ToArray();
        var trackFactor = Enumerable.Repeat(1.0, tracks.Count).ToArray();
        var hourFactor = Enumerable.Repeat(1.0, hours.Count).ToArray();
        var dayFactor = Enumerable.Repeat(1.0, days.Count).ToArray();
        var monthFactor = Enumerable.Repeat(1.0, months.Count).ToArray();
        var yearFactor = Enumerable.Repeat(1.0, years.Count).ToArray();
        var personFactor = new Dictionary<long, double>();
        var picked = new bool[n];
        var left = budgetMs;
        while (true)
        {
            var best = -1;
            var bestValue = 0.0;
            for (var i = 0; i < n; i++)
            {
                if (picked[i] || shots[i].LengthMs > left) continue;
                var value = shots[i].Worth * videoFactor[video[i]] * hourFactor[hour[i]] * dayFactor[day[i]] * monthFactor[month[i]] * yearFactor[year[i]] *
                            (track[i] >= 0 ? trackFactor[track[i]] : 1) * (SeenAlready(i) ? SameTimeFactor : 1) *
                            shots[i].PersonIds.Aggregate(1.0, (f, p) => f * personFactor.GetValueOrDefault(p, 1));
                if (value > bestValue) (best, bestValue) = (i, value);
            }
            if (best < 0) break;
            picked[best] = true;
            left -= shots[best].LengthMs;
            videoFactor[video[best]] *= VideoDecay;
            if (track[best] >= 0) trackFactor[track[best]] *= TrackDecay;
            hourFactor[hour[best]] *= HourDecay;
            dayFactor[day[best]] *= DayDecay;
            monthFactor[month[best]] *= MonthDecay;
            yearFactor[year[best]] *= YearDecay;
            foreach (var p in shots[best].PersonIds) personFactor[p] = personFactor.GetValueOrDefault(p, 1) * PersonDecay;
        }
        return shots.Where((_, i) => picked[i]).ToList();

        // Half of it or more is a time of the same video that is taken already.
        bool SeenAlready(int i)
        {
            for (var k = 0; k < n; k++)
                if (picked[k] && k != i && video[k] == video[i] &&
                    Math.Min(shots[k].EndMs, shots[i].EndMs) - Math.Max(shots[k].StartMs, shots[i].StartMs) >= shots[i].LengthMs / 2)
                    return true;
            return false;
        }

        static int Index(Dictionary<long, int> known, long key)
        {
            if (!known.TryGetValue(key, out var index)) known[key] = index = known.Count;
            return index;
        }
    }
}
