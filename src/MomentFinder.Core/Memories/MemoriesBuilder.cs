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
    /// <summary>How long the cut of such a video is at most (and never longer than a moment may be).</summary>
    private const int PlainCutMs = 8000;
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

    public MemoriesPlan Build(MemoriesOptions o, int seed = 0)
    {
        var persons = o.PersonIds.Distinct().ToList();
        var items = repo.Query(new MediaFilter
        {
            SourceId = o.SourceId,
            Folder = o.SourceId == null ? null : o.Folder,
            Kind = o.Show switch { MemoriesShow.Photos => MediaKind.Photo, MemoriesShow.Videos => MediaKind.Video, _ => null },
            From = o.FromYear is { } from ? Ms(from) : null,
            To = o.ToYear is { } to ? Ms(to + 1) : null,
            PersonIds = o.Together ? persons : [],
            AnyPersonIds = o.Together ? [] : persons,
        });
        // 360 pictures need the view that looks around: not in a show that plays by itself.
        var flat = items.Where(i => !Fisheye360.IsDualFisheye(i.RelPath)).ToList();
        var leftOut = items.Count - flat.Count;
        flat = OnePerFile(flat);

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
        var videos = flat.Where(i => i.IsVideo).ToDictionary(i => i.Id);
        if (videos.Count > 0)
        {
            var found = InterestingMoments.Find(repo.Db, persons.Count > 0 ? persons : null, videos.Keys.ToHashSet());
            foreach (var video in found)
                foreach (var moment in video.Moments)
                {
                    if (o.Together && !persons.All(moment.PersonIds.Contains)) continue;
                    var (start, end) = Middle(moment.StartMs, moment.EndMs, o.MomentSeconds * 1000);
                    shots.Add(new Shot(videos[video.MediaId], start, end, MomentWorth(moment), ShotKind.Video));
                }
            // Nobody chosen: a video without anybody named (the view, the place) is there with one cut.
            if (persons.Count == 0)
            {
                var withPeople = found.Select(v => v.MediaId).ToHashSet();
                foreach (var video in videos.Values.Where(v => !withPeople.Contains(v.Id)))
                {
                    var (start, end) = CalmCut(video.DurationMs ?? 0, scenes?.RowsOf(video.Id) ?? [], Math.Min(PlainCutMs, o.MomentSeconds * 1000));
                    if (end > start) shots.Add(new Shot(video, start, end, PlainVideoWorth, ShotKind.Video));
                }
            }
        }

        var chosen = Choose(shots, o, seed);
        return new MemoriesPlan(chosen, chosen.Sum(s => (long)s.LengthMs), leftOut, alike);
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
        var inTime = all.OrderBy(s => s.Item.TakenAt).ThenBy(s => s.Item.Id).ThenBy(s => s.StartMs).ToList();
        var chosen = o.Length switch
        {
            MemoriesLength.PerYear => inTime.GroupBy(s => s.Item.Taken.Year).SelectMany(year => Fill(year.ToList(), o.PerYearMinutes * 60_000L)).ToList(),
            MemoriesLength.InTotal => Fill(inTime, o.TotalMinutes * 60_000L),
            _ => inTime,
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
    /// The shots (in time order) that fit the length: the most worth first, each one taken making the others near
    /// it in time (and of the same video) worth less, so the choice spreads. Returned in time order.
    /// </summary>
    internal static List<Shot> Fill(List<Shot> shots, long budgetMs)
    {
        if (shots.Sum(s => (long)s.LengthMs) <= budgetMs) return shots;
        var n = shots.Count;
        var video = new int[n];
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
            hour[i] = Index(hours, (taken.Year * 400L + taken.DayOfYear) * 24 + taken.Hour);
            day[i] = Index(days, taken.Year * 400 + taken.DayOfYear);
            month[i] = Index(months, taken.Year * 12 + taken.Month);
            year[i] = Index(years, taken.Year);
        }
        var videoFactor = Enumerable.Repeat(1.0, videos.Count).ToArray();
        var hourFactor = Enumerable.Repeat(1.0, hours.Count).ToArray();
        var dayFactor = Enumerable.Repeat(1.0, days.Count).ToArray();
        var monthFactor = Enumerable.Repeat(1.0, months.Count).ToArray();
        var yearFactor = Enumerable.Repeat(1.0, years.Count).ToArray();
        var picked = new bool[n];
        var left = budgetMs;
        while (true)
        {
            var best = -1;
            var bestValue = 0.0;
            for (var i = 0; i < n; i++)
            {
                if (picked[i] || shots[i].LengthMs > left) continue;
                var value = shots[i].Worth * videoFactor[video[i]] * hourFactor[hour[i]] * dayFactor[day[i]] * monthFactor[month[i]] * yearFactor[year[i]];
                if (value > bestValue) (best, bestValue) = (i, value);
            }
            if (best < 0) break;
            picked[best] = true;
            left -= shots[best].LengthMs;
            videoFactor[video[best]] *= VideoDecay;
            hourFactor[hour[best]] *= HourDecay;
            dayFactor[day[best]] *= DayDecay;
            monthFactor[month[best]] *= MonthDecay;
            yearFactor[year[best]] *= YearDecay;
        }
        return shots.Where((_, i) => picked[i]).ToList();

        static int Index(Dictionary<long, int> known, long key)
        {
            if (!known.TryGetValue(key, out var index)) known[key] = index = known.Count;
            return index;
        }
    }
}
