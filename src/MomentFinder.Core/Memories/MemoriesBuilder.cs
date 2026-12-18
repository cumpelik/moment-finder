using MomentFinder.Analysis;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.People;

namespace MomentFinder.Memories;

/// <summary>
/// Puts together what to show for a choice of people, place and years from what the library knows already (nothing
/// is read again): the photos they are on, and the moments of the videos where they are big for a few seconds
/// (InterestingMoments). When not everything fits the asked length, the best is taken and spread over the days,
/// months and years, so one afternoon of a hundred photos does not take the place of the rest of the year.
/// Only people the library is sure about count (named by the user or matched), not the guesses with a question mark.
/// </summary>
public sealed class MemoriesBuilder(MediaRepository repo, PeopleRepository people)
{
    /// <summary>A photo nobody named is on (a landscape of the trip).</summary>
    private const double PlainPhotoWorth = 0.2;
    /// <summary>A face this tall in the picture (or taller) counts fully.</summary>
    private const double FullFaceHeight = 0.25;
    /// <summary>A figure without a clear face: this tall counts fully, and still less than a face.</summary>
    private const double FullBodyHeight = 0.6;
    /// <summary>Another wanted person on the same photo adds this part of their own worth.</summary>
    private const double OthersWeight = 0.2;

    /// <summary>Each shot already taken from the same day, month and year makes the next one from there worth this much less.</summary>
    private const double DayDecay = 0.6, MonthDecay = 0.85, YearDecay = 0.93;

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
        var photos = flat.Where(i => !i.IsVideo).ToList();
        if (photos.Count > 0)
        {
            var wanted = photos.Select(p => p.Id).ToHashSet();
            var looks = people.PhotoLooks(persons.Count > 0 ? persons : null)
                .Where(l => wanted.Contains(l.MediaId)).ToLookup(l => l.MediaId);
            foreach (var photo in photos)
                shots.Add(new Shot(photo, 0, o.PhotoSeconds * 1000, PhotoWorth(looks[photo.Id]), ShotKind.Photo));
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
        }

        var chosen = Choose(shots, o, seed);
        return new MemoriesPlan(chosen, chosen.Sum(s => (long)s.LengthMs), leftOut);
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
    /// The shots (in time order) that fit the length: the most worth first, each one taken making the others of its
    /// day, month and year worth less, so the choice spreads. Returned in time order.
    /// </summary>
    internal static List<Shot> Fill(List<Shot> shots, long budgetMs)
    {
        if (shots.Sum(s => (long)s.LengthMs) <= budgetMs) return shots;
        var n = shots.Count;
        var day = new int[n];
        var month = new int[n];
        var year = new int[n];
        var days = new Dictionary<int, int>();
        var months = new Dictionary<int, int>();
        var years = new Dictionary<int, int>();
        for (var i = 0; i < n; i++)
        {
            var taken = shots[i].Item.Taken;
            day[i] = Index(days, taken.Year * 400 + taken.DayOfYear);
            month[i] = Index(months, taken.Year * 12 + taken.Month);
            year[i] = Index(years, taken.Year);
        }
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
                var value = shots[i].Worth * dayFactor[day[i]] * monthFactor[month[i]] * yearFactor[year[i]];
                if (value > bestValue) (best, bestValue) = (i, value);
            }
            if (best < 0) break;
            picked[best] = true;
            left -= shots[best].LengthMs;
            dayFactor[day[best]] *= DayDecay;
            monthFactor[month[best]] *= MonthDecay;
            yearFactor[year[best]] *= YearDecay;
        }
        return shots.Where((_, i) => picked[i]).ToList();

        static int Index(Dictionary<int, int> known, int key)
        {
            if (!known.TryGetValue(key, out var index)) known[key] = index = known.Count;
            return index;
        }
    }
}
