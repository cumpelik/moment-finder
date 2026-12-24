using Dapper;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Memories;
using MomentFinder.People;

namespace MomentFinder.Tests;

/// <summary>
/// What to show for a choice of people, place and years: the photos, the moments, and what fits the asked length. One
/// at a time with the cloud tests: a video in the cloud is looked for through the app's one shared cloud setup.
/// </summary>
[Collection("Cloud")]
public class MemoriesTests
{
    private static long At(int year, int month, int day, int hour = 12) =>
        new DateTimeOffset(year, month, day, hour, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static Shot Photo(long id, long takenAt, double worth = 0.5, int seconds = 5) =>
        new(new MediaItem { Id = id, Kind = MediaKind.Photo, TakenAt = takenAt, RelPath = id + ".jpg" }, 0, seconds * 1000, worth, ShotKind.Photo);

    /// <summary>A library with Eva and Petr: photos and videos are added with who is on them.</summary>
    private sealed class People : IDisposable
    {
        public TestLibrary Lib { get; } = new();
        public Source Source { get; }
        public PeopleRepository Repo { get; }
        public long Eva { get; }
        public long Petr { get; }
        private long _track = 100;

        public People()
        {
            Source = Lib.AddSource();
            Repo = new PeopleRepository(Lib.Db);
            Eva = Repo.CreatePerson("Eva").Id;
            Petr = Repo.CreatePerson("Petr").Id;
        }

        public MemoriesBuilder Builder => new(Lib.Repo, Repo);

        /// <summary>This library's cloud setup: the one a cloud test left behind points to a library already deleted.</summary>
        public void OwnCloudSetup() =>
            MediaFiles.Configure(new Rclone(Path.Combine(Lib.Root, "rclone.conf")), Path.Combine(Lib.Root, "cache"), Lib.Repo.LocalTwinPath);

        public long Photo(string name, long takenAt, params long[] persons)
        {
            using var c = Lib.Db.Open();
            var id = c.ExecuteScalar<long>("""
                INSERT INTO media(source_id, rel_path, kind, size, mtime, taken_at) VALUES(@source, @name, 1, 1, 1, @takenAt) RETURNING id
                """, new { source = Source.Id, name, takenAt });
            foreach (var person in persons)
                c.Execute("INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, embedding, person_id) VALUES(@id, 0, 1, 0, 0, 0.2, 0.3, 1, 0.9, x'00', @person)",
                    new { id, person });
            return id;
        }

        /// <summary>A video of a minute; each person is big in it from their second on, for five seconds.</summary>
        public long Video(string name, long takenAt, params (long Person, int FromSecond)[] persons)
        {
            using var c = Lib.Db.Open();
            var id = c.ExecuteScalar<long>("""
                INSERT INTO media(source_id, rel_path, kind, size, mtime, taken_at, duration_ms) VALUES(@source, @name, 2, 1, 1, @takenAt, 60000) RETURNING id
                """, new { source = Source.Id, name, takenAt });
            foreach (var (person, from) in persons)
            {
                var track = _track++;
                c.Execute("INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, track, embedding, person_id) VALUES(@id, @t, 1, 0, 0, 0.2, 0.5, 1, 1, @track, x'00', @person)",
                    new { id, t = from * 1000, track, person });
                for (var t = from * 1000; t <= from * 1000 + 5000; t += 1000)
                    c.Execute("INSERT INTO track_box(media_id, track, time_ms, x, y, w, h) VALUES(@id, @track, @t, 0, 0, 0.2, 0.5)", new { id, track, t });
            }
            return id;
        }

        public void Dispose() => Lib.Dispose();
    }

    [Fact]
    public void MomentsOfOnePersonInTheChosenVideos()
    {
        using var p = new People();
        var both = p.Video("both.mp4", At(2020, 7, 1), (p.Eva, 5), (p.Petr, 30));
        var petr = p.Video("petr.mp4", At(2020, 7, 2), (p.Petr, 5));
        var other = p.Video("other.mp4", At(2020, 7, 3), (p.Eva, 5));

        // Everybody, everywhere: as before.
        Assert.Equal(3, InterestingMoments.Find(p.Lib.Db).Count);

        var eva = InterestingMoments.Find(p.Lib.Db, [p.Eva], null);
        Assert.Equal([both, other], eva.Select(v => v.MediaId).Order());
        // Only her part of the video with both of them.
        var moment = Assert.Single(eva.Single(v => v.MediaId == both).Moments);
        Assert.Equal([p.Eva], moment.PersonIds);
        Assert.InRange(moment.StartMs, 3000, 5000);

        Assert.Equal([both], InterestingMoments.Find(p.Lib.Db, [p.Eva], [both, petr]).Select(v => v.MediaId));
        Assert.Empty(InterestingMoments.Find(p.Lib.Db, [p.Eva], [petr]));
        Assert.Empty(InterestingMoments.Find(p.Lib.Db, [], null));
    }

    [Fact]
    public void AnyOfThePeopleOrAllOfThem()
    {
        using var p = new People();
        var eva = p.Photo("eva.jpg", At(2020, 1, 1), p.Eva);
        var petr = p.Photo("petr.jpg", At(2020, 1, 2), p.Petr);
        var both = p.Photo("both.jpg", At(2020, 1, 3), p.Eva, p.Petr);
        p.Photo("nobody.jpg", At(2020, 1, 4));

        Assert.Equal([eva, petr, both], p.Lib.Repo.Query(new MediaFilter { AnyPersonIds = [p.Eva, p.Petr] }).Select(i => i.Id).Order());
        Assert.Equal([both], p.Lib.Repo.Query(new MediaFilter { PersonIds = [p.Eva, p.Petr] }).Select(i => i.Id));
    }

    [Fact]
    public void APersonsPhotosAndMomentsInTimeOrder()
    {
        using var p = new People();
        var first = p.Photo("2019/a.jpg", At(2019, 5, 1), p.Eva);
        var video = p.Video("2020/ski.mp4", At(2020, 2, 1), (p.Eva, 10), (p.Petr, 40));
        var last = p.Photo("2021/b.jpg", At(2021, 5, 1), p.Eva, p.Petr);
        p.Photo("2021/petr.jpg", At(2021, 6, 1), p.Petr);

        var plan = p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva], PhotoSeconds = 4 });
        Assert.Equal([first, video, last], plan.Shots.Select(s => s.Item.Id));
        var moment = plan.Shots[1];
        Assert.True(moment.IsVideo);
        // Her five seconds with a second before and after, not Petr's part.
        Assert.InRange(moment.StartMs, 8000, 10000);
        Assert.InRange(moment.EndMs, 15000, 17000);
        Assert.Equal(4000, plan.Shots[0].LengthMs);
        Assert.Equal(plan.Shots.Sum(s => (long)s.LengthMs), plan.TotalMs);

        // Newest first, only photos, only one year.
        Assert.Equal([last, first], p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva], Show = MemoriesShow.Photos, Order = MemoriesOrder.NewestFirst })
            .Shots.Select(s => s.Item.Id));
        Assert.Equal([video], p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva], FromYear = 2020, ToYear = 2020 }).Shots.Select(s => s.Item.Id));
        // Only where both are: the photo of both; the video has them at different times.
        Assert.Equal([last], p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva, p.Petr], Together = true }).Shots.Select(s => s.Item.Id));
        // A folder of the source.
        Assert.Equal([first], p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva], SourceId = p.Source.Id, Folder = "2019" }).Shots.Select(s => s.Item.Id));
    }

    [Fact]
    public void AShortMomentGetsSomeOfTheVideoAroundIt()
    {
        // Two seconds in the middle of a minute: six, as much before as after.
        Assert.Equal((28_000, 34_000), MemoriesBuilder.Fit(30_000, 32_000, 60_000, 6000, 12000));
        // At the start or the end of the video: from there.
        Assert.Equal((0, 6000), MemoriesBuilder.Fit(500, 2500, 60_000, 6000, 12000));
        Assert.Equal((54_000, 60_000), MemoriesBuilder.Fit(58_000, 59_500, 60_000, 6000, 12000));
        // A video shorter than that: all of it.
        Assert.Equal((0, 4000), MemoriesBuilder.Fit(1000, 2000, 4000, 6000, 12000));
        // Long enough already: as it is; too long: its middle.
        Assert.Equal((10_000, 18_000), MemoriesBuilder.Fit(10_000, 18_000, 60_000, 6000, 12000));
        Assert.Equal((9000, 21000), MemoriesBuilder.Fit(0, 30000, 60_000, 6000, 12000));
    }

    [Fact]
    public void ALongMomentPlaysItsMiddle()
    {
        Assert.Equal((2000, 9000), MemoriesBuilder.Middle(2000, 9000, 12000));
        Assert.Equal((9000, 21000), MemoriesBuilder.Middle(0, 30000, 12000));
    }

    [Fact]
    public void AClearBigFaceIsWorthMoreThanAFigureFarAway()
    {
        var face = MemoriesBuilder.PhotoWorth([new PhotoLook { PersonId = 1, Kind = Analysis.DetectionKind.Face, H = 0.3f, Quality = 0.9f }]);
        var small = MemoriesBuilder.PhotoWorth([new PhotoLook { PersonId = 1, Kind = Analysis.DetectionKind.Face, H = 0.05f, Quality = 0.4f }]);
        var figure = MemoriesBuilder.PhotoWorth([new PhotoLook { PersonId = 1, Kind = Analysis.DetectionKind.Body, H = 0.3f, Quality = 0.9f }]);
        var nobody = MemoriesBuilder.PhotoWorth([]);
        Assert.True(face > small && small > figure && figure > nobody);
    }

    [Fact]
    public void AYearKeepsToItsLengthAndSpreadsOverItsDays()
    {
        var shots = new List<Shot>();
        // A hundred photos of one afternoon, and one photo in each of five other months; 2021 has only three photos.
        for (var i = 0; i < 100; i++) shots.Add(Photo(i, At(2020, 7, 14) + i * 1000));
        for (var m = 1; m <= 5; m++) shots.Add(Photo(200 + m, At(2020, m, 3)));
        for (var i = 0; i < 3; i++) shots.Add(Photo(300 + i, At(2021, 3, 1 + i)));

        var chosen = MemoriesBuilder.Choose(shots, new MemoriesOptions { Length = MemoriesLength.PerYear, PerYearMinutes = 1 }, 0);
        var of2020 = chosen.Where(s => s.Item.Taken.Year == 2020).ToList();
        // A minute of photos of five seconds.
        Assert.Equal(12, of2020.Count);
        // Every other month is there; the afternoon did not take it all.
        Assert.Equal(5, of2020.Count(s => s.Item.Id >= 200));
        // A year that fits is whole.
        Assert.Equal(3, chosen.Count(s => s.Item.Taken.Year == 2021));
        // In time order.
        Assert.Equal(chosen.OrderBy(s => s.Item.TakenAt).Select(s => s.Item.Id), chosen.Select(s => s.Item.Id));
    }

    [Fact]
    public void TheBestComeFirstWhenNotAllFits()
    {
        var shots = Enumerable.Range(0, 20).Select(i => Photo(i, At(2020, 1, 1 + i), worth: i == 7 || i == 13 ? 0.9 : 0.3)).ToList();
        var chosen = MemoriesBuilder.Choose(shots, new MemoriesOptions { Length = MemoriesLength.InTotal, TotalMinutes = 1 }, 0);
        Assert.Equal(12, chosen.Count);
        Assert.Contains(chosen, s => s.Item.Id == 7);
        Assert.Contains(chosen, s => s.Item.Id == 13);
    }

    [Fact]
    public void ShuffleIsTheSameForTheSameSeed()
    {
        var shots = Enumerable.Range(0, 30).Select(i => Photo(i, At(2020, 1, 1) + i)).ToList();
        var o = new MemoriesOptions { Order = MemoriesOrder.Shuffle };
        var a = MemoriesBuilder.Choose(shots, o, 5).Select(s => s.Item.Id).ToList();
        Assert.Equal(a, MemoriesBuilder.Choose(shots, o, 5).Select(s => s.Item.Id));
        Assert.NotEqual(a, shots.Select(s => s.Item.Id));
        Assert.Equal(a.Order(), shots.Select(s => s.Item.Id));
    }

    [Fact]
    public void OfASeriesOfTheSameViewTheBestOneStays()
    {
        float[] Unit(double angle) => [(float)Math.Cos(angle), (float)Math.Sin(angle)];
        // Three of the same view within a minute (the middle one is the best), another view right after, and the
        // first view once more in the evening, only roughly alike.
        var shots = new List<Shot>
        {
            Photo(1, At(2020, 7, 1, 10), 0.5), Photo(2, At(2020, 7, 1, 10) + 20_000, 0.9), Photo(3, At(2020, 7, 1, 10) + 40_000, 0.6),
            Photo(4, At(2020, 7, 1, 10) + 60_000, 0.5), Photo(5, At(2020, 7, 1, 19), 0.5), Photo(6, At(2020, 7, 1, 19) + 10_000, 0.5),
        };
        var vectors = new Dictionary<long, float[]?>
        {
            [1] = Unit(0), [2] = Unit(0.05), [3] = Unit(0.1), [4] = Unit(1.2),
            // 0.3 rad from the first view: alike 0.955, not enough hours later.
            [5] = Unit(0.3),
            // Not known to the search yet.
            [6] = null,
        };
        var kept = MemoriesBuilder.OneOfEachView(shots, id => vectors[id]);
        Assert.Equal([2L, 4, 5, 6], kept.Select(s => s.Item.Id));
    }

    [Fact]
    public void AVideoWithoutNamedPeopleGivesItsMostTypicalPart()
    {
        // A minute: the ground at the start, the view for most of it, the swing away at the end.
        var frames = new List<Vectors.VectorRow>();
        for (var t = 0; t < 60_000; t += 5000)
            frames.Add(new Vectors.VectorRow(1, t, t < 10_000 ? [0f, 1f] : t >= 50_000 ? [-1f, 0f] : [1f, 0.01f * (t / 5000 - 6)]));
        var (start, end) = MemoriesBuilder.CalmCut(60_000, frames, 8000);
        Assert.Equal(8000, end - start);
        Assert.InRange(start, 10_000, 42_000);
        // Shorter than a cut: the whole of it; nothing known about it: its middle.
        Assert.Equal((0, 5000), MemoriesBuilder.CalmCut(5000, [], 8000));
        Assert.Equal((26_000, 34_000), MemoriesBuilder.CalmCut(60_000, [], 8000));
    }

    [Fact]
    public void AFolderWithNobodyChosenHasItsViewsAndItsPeople()
    {
        using var p = new People();
        var photo = p.Photo("trip/a.jpg", At(2023, 6, 1));
        var eva = p.Photo("trip/eva.jpg", At(2023, 6, 1, 13), p.Eva);
        var view = p.Video("trip/view.mp4", At(2023, 6, 2));
        var ski = p.Video("trip/ski.mp4", At(2023, 6, 3), (p.Eva, 20));
        p.Photo("other/b.jpg", At(2023, 6, 4));

        var plan = p.Builder.Build(new MemoriesOptions { SourceId = p.Source.Id, Folder = "trip" });
        Assert.Equal([photo, eva, view, ski], plan.Shots.Select(s => s.Item.Id));
        // The video with nobody named plays its middle, as long as its scene is; the other one Eva's moment.
        var length = MemoriesBuilder.PlainLength(view, 6000, 12000);
        Assert.Equal((30_000 - length / 2, 30_000 - length / 2 + length), (plan.Shots[2].StartMs, plan.Shots[2].EndMs));
        Assert.InRange(plan.Shots[3].StartMs, 18_000, 20_000);
        // Somebody named is worth more than a view, a moving view more than a still one.
        Assert.True(plan.Shots[1].Worth > plan.Shots[2].Worth && plan.Shots[2].Worth > plan.Shots[0].Worth);
        // With somebody chosen the views are not there.
        Assert.Equal([eva, ski], p.Builder.Build(new MemoriesOptions { SourceId = p.Source.Id, Folder = "trip", PersonIds = [p.Eva] }).Shots.Select(s => s.Item.Id));
    }

    [Fact]
    public void SeveralFoldersChosenTogetherAreOnePlace()
    {
        using var p = new People();
        var first = p.Photo("trip/03/a.jpg", At(2026, 4, 3));
        var second = p.Photo("trip/04/b.jpg", At(2026, 4, 4));
        p.Photo("trip/Renders/made.jpg", At(2026, 4, 5));
        p.Photo("trip/04x/c.jpg", At(2026, 4, 4));

        var plan = p.Builder.Build(new MemoriesOptions { Folders = [new FolderRef(p.Source.Id, "trip/03"), new FolderRef(p.Source.Id, "trip/04")] });

        // The two days only: not what was made of them next to them, nor a folder whose name only starts the same.
        Assert.Equal([first, second], plan.Shots.Select(s => s.Item.Id));
    }

    [Fact]
    public void A360VideoGoesFromOnePersonToAnother()
    {
        static InterestingMoments.Run360 Run(long track, int from, int to, double height = 0.1) =>
            new(1, track, 0, from, to, (to - from) / 1000.0 * 0.5, [], height);
        // The one with the camera seen all the time, two others while they ski along, nobody for a while.
        var holder = Run(1, 0, 60_000, 0.45);
        var scenes = MemoriesBuilder.Follow([holder, Run(2, 0, 25_000), Run(3, 5000, 30_000), Run(4, 70_000, 80_000)], 6000, 12000);
        // One after another, never the same seconds twice, each as long as a scene may be.
        Assert.All(scenes.Zip(scenes.Skip(1)), p => Assert.True(p.Second.Start >= p.First.End));
        Assert.All(scenes, s => Assert.InRange(s.End - s.Start, 1000, 12000));
        // While the others are there the view goes from one to another, not only along the one with the camera.
        var early = scenes.Where(s => s.Start < 25_000).Select(s => s.Run.Track).ToList();
        Assert.Contains(2L, early);
        Assert.Contains(3L, early);
        Assert.All(early.Zip(early.Skip(1)), p => Assert.NotEqual(p.First, p.Second));
        // Then him, then after the gap the one who comes.
        Assert.Contains(scenes, s => s.Run.Track == 1 && s.Start >= 25_000);
        Assert.Equal(4, scenes[^1].Run.Track);
        Assert.Empty(MemoriesBuilder.Follow([], 6000, 12000));
    }

    [Fact]
    public void NobodyIsFollowedSceneAfterScene()
    {
        static InterestingMoments.Run360 Run(long track, long person, int from, int to) =>
            new(1, track, person, from, to, (to - from) / 1000.0 * 0.5, [], 0.1);
        // One skier seen for two minutes, nobody else: two scenes of them in a row at most, then the video ends.
        var alone = MemoriesBuilder.Follow([Run(1, 0, 0, 120_000)], 6000, 12000);
        Assert.InRange(alone.Count, 1, 2);
        // Eva on two tracks (the analysis lost her for a moment) and Adam: she is one person, and they take turns.
        var two = MemoriesBuilder.Follow([Run(1, 7, 0, 30_000), Run(2, 7, 30_000, 60_000), Run(3, 8, 0, 60_000)], 6000, 12000);
        Assert.All(two.Zip(two.Skip(1)), p => Assert.NotEqual(p.First.Run.PersonId, p.Second.Run.PersonId));
        Assert.InRange(two.Count(s => s.Run.PersonId == 7), 2, 4);
    }

    [Fact]
    public void EverybodyGetsAFairPartOfTheShots()
    {
        // Eva is on ten photos (a little better ones), Adam on three; there is room for six.
        var shots = Enumerable.Range(0, 13).Select(i => Photo(i, At(2020, 1, 1), i < 10 ? 0.55 : 0.5) with { PersonIds = [i < 10 ? 7L : 8L] }).ToList();
        var chosen = MemoriesBuilder.Fill(shots, 30_000);
        Assert.Equal(6, chosen.Count);
        // Adam not left out, Eva at least as much.
        Assert.InRange(chosen.Count(s => s.PersonIds[0] == 8), 2, 3);
    }

    [Fact]
    public void TheOneWithTheCameraGetsTheirPartOfThe360Scenes()
    {
        static Shot Scene(long video, int from, double worth, bool holder = false) =>
            new(new MediaItem { Id = video, Kind = MediaKind.Video, TakenAt = At(2026, 4, 3) + video * 600_000, RelPath = $"VID_{video}.insv" },
                from, from + 10_000, worth, ShotKind.Video) { Track = holder ? 1 : 2, Holder = holder };
        // Ten rides: in each somebody skiing along, and the one with the camera (the biggest of all, all the time).
        var shots = Enumerable.Range(1, 10).SelectMany(v => new[] { Scene(v, 0, 0.6), Scene(v, 10_000, 0.85, holder: true) }).ToList();
        static int Holder(IEnumerable<Shot> of) => of.Count(s => s.Holder);

        // A minute of it: two scenes of ten of the holder at 20 %, however much each is worth; none at 0, half at 50.
        var fifth = MemoriesBuilder.Fill(shots, 100_000, 20);
        Assert.Equal((10, 2), (fifth.Count, Holder(fifth)));
        Assert.Equal(0, Holder(MemoriesBuilder.Fill(shots, 100_000, 0)));
        Assert.Equal(5, Holder(MemoriesBuilder.Fill(shots, 100_000, 50)));
        // From different rides, in time order.
        Assert.Equal(2, fifth.Where(s => s.Holder).Select(s => s.Item.Id).Distinct().Count());
        Assert.Equal(fifth.OrderBy(s => s.Item.TakenAt).ThenBy(s => s.StartMs), fifth);
        // Everything: all the others, and of the holder as much as makes a fifth of the whole.
        var everything = MemoriesBuilder.Fill(shots, long.MaxValue, 20);
        Assert.Equal((10, 2), (everything.Count(s => !s.Holder), Holder(everything)));
        // Nobody else in the videos: still only their part of what the length would take of them.
        var alone = shots.Where(s => s.Holder).ToList();
        Assert.Equal(2, MemoriesBuilder.Fill(alone, long.MaxValue, 20).Count);
        Assert.Single(MemoriesBuilder.Fill(alone, 50_000, 20));
    }

    [Fact]
    public void TheOneWithTheCameraGivesWayToTheOthers()
    {
        static Shot Scene(int from, int to, double worth, bool holder) =>
            new(new MediaItem { Id = 1, Kind = MediaKind.Video, TakenAt = At(2026, 4, 3), RelPath = "VID_1.insv" }, from, to, worth, ShotKind.Video)
                { Track = holder ? 1 : 2, Holder = holder };
        // Worth more than the skier, but in the picture all the time: the skier's seconds stay the skier's.
        var kept = MemoriesBuilder.OnePerMoment([Scene(0, 20_000, 0.85, holder: true), Scene(5000, 12_000, 0.5, holder: false)], 6000);
        Assert.Equal([(5000, 12_000, false), (12_000, 20_000, true)], kept.Select(s => (s.StartMs, s.EndMs, s.Holder)));
    }

    [Fact]
    public void AJumpIsFeltByTheCamerasSensors()
    {
        // A second a thousand samples: riding (weight about 1, shaking), 0.5 s in the air at 5 s, a turn's light
        // moment of 0.2 s at 8 s (not a jump), standing still from 10 s.
        var seconds = new double[12_000];
        var accel = new System.Numerics.Vector3[seconds.Length];
        var random = new Random(3);
        for (var i = 0; i < seconds.Length; i++)
        {
            var t = seconds[i] = i / 1000.0;
            var g = t is >= 5 and < 5.5 ? 0.05 : t is >= 8 and < 8.2 ? 0.2 : t >= 10 ? 1 : 1 + 0.5 * Math.Sin(2 * Math.PI * 7 * t) + (random.NextDouble() - 0.5) * 0.1;
            accel[i] = new System.Numerics.Vector3(0, 0, (float)g);
        }
        var ride = Ride360.Find(seconds, accel);
        var jump = Assert.Single(ride.Jumps);
        Assert.InRange(jump.TakeOffMs, 4980, 5030);
        Assert.InRange(jump.AirMs, 450, 520);
        // Riding shakes, standing does not: the hardest part is the ride.
        Assert.True(ride.ShakingIn(1000, 4000) > 0.2);
        Assert.True(ride.ShakingIn(10_000, 12_000) < 0.05);
        Assert.True(ride.Factor(1000, 4000) > ride.Factor(10_000, 12_000));
        Assert.InRange(ride.Hardest(3000, 12_000), 0, 7000);
        Assert.True(MemoriesBuilder.JumpWorth(jump) > 0.8);
    }

    [Fact]
    public void ScenesAreNotAllOfOneLength()
    {
        var lengths = Enumerable.Range(1, 40).Select(id => MemoriesBuilder.Varied(id, 5000, 6000, 12000)).ToList();
        Assert.All(lengths, l => Assert.InRange(l, 6000, 12000));
        Assert.All(lengths, l => Assert.Equal(0, l % 500));
        Assert.True(lengths.Distinct().Count() >= 8, string.Join(",", lengths));
        // The same place of the same video: the same length (the plan does not change when made again).
        Assert.Equal(lengths, Enumerable.Range(1, 40).Select(id => MemoriesBuilder.Varied(id, 5000, 6000, 12000)));
        Assert.Equal(6000, MemoriesBuilder.Varied(1, 0, 6000, 6000));

        // A video without people: between the shortest and two thirds of the way up.
        Assert.All(Enumerable.Range(1, 40), id => Assert.InRange(MemoriesBuilder.PlainLength(id, 6000, 12000), 6000, 10000));
        // A moment: a short one a little over the shortest, a long one cut in the upper half.
        Assert.All(Enumerable.Range(1, 40), id =>
        {
            var (least, most) = MemoriesBuilder.MomentLengths(id, 1000, 6000, 12000);
            Assert.InRange(least, 6000, 8000);
            Assert.InRange(most, 9000, 12000);
        });
    }

    [Fact]
    public void TheSameTimeOfAVideoIsNotTakenTwice()
    {
        var video = new MediaItem { Id = 1, Kind = MediaKind.Video, TakenAt = At(2020, 1, 1), RelPath = "a.insv" };
        var other = new MediaItem { Id = 2, Kind = MediaKind.Video, TakenAt = At(2020, 1, 1) + 60_000, RelPath = "b.insv" };
        // Two people followed through the same seconds, and somebody in another video, a little less worth.
        var shots = new List<Shot>
        {
            new(video, 0, 10_000, 0.9, ShotKind.Video) { Track = 1 }, new(video, 0, 10_000, 0.9, ShotKind.Video) { Track = 2 },
            new(other, 0, 10_000, 0.6, ShotKind.Video) { Track = 3 },
        };
        // Everything fits, and still the same seconds are there once (the one more worth, Track 1 here: the first).
        var chosen = MemoriesBuilder.Choose(shots, new MemoriesOptions { Length = MemoriesLength.InTotal, TotalMinutes = 1 }, 0);
        Assert.Equal([1L, 3L], chosen.Select(s => s.Track!.Value));
        // A shot that shows partly the same seconds keeps only its own ones.
        var later = new Shot(video, 6000, 16_000, 0.5, ShotKind.Video) { Track = 4 };
        var trimmed = MemoriesBuilder.OnePerMoment([shots[0], later]);
        Assert.Equal((10_000, 16_000), (trimmed[1].StartMs, trimmed[1].EndMs));
        var two = MemoriesBuilder.Fill(shots, 20_000);
        Assert.Equal([1L, 2L], two.Select(s => s.Item.Id).Order());
    }

    [Fact]
    public void A360VideoOnlyInTheCloudIsTakenToo()
    {
        using var p = new People();
        var cloud = p.Lib.Repo.AddSource(SourceKinds.Cloud, Path.Combine(p.Lib.Root, "cache"), "Store", "nowhere:bucket");
        p.OwnCloudSetup();
        long Video360(long source, string name)
        {
            using var c = p.Lib.Db.Open();
            var id = c.ExecuteScalar<long>("""
                INSERT INTO media(source_id, rel_path, kind, size, mtime, taken_at, duration_ms) VALUES(@source, @name, 2, 1, 1, @at, 60000) RETURNING id
                """, new { source, name, at = At(2024, 2, 1) });
            var track = c.ExecuteScalar<long>("""
                INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, embedding, person_id) VALUES(@id, 5000, 2, 0.5, 0.4, 0.03, 0.08, 1, 1, x'00', @eva) RETURNING id
                """, new { id, eva = p.Eva });
            c.Execute("UPDATE detection SET track=@track WHERE id=@track", new { track });
            for (var t = 5000; t <= 15000; t += 1000)
                c.Execute("INSERT INTO track_box(media_id, track, time_ms, x, y, w, h) VALUES(@id, @track, @t, 0.5, 0.4, 0.03, 0.08)", new { id, track, t });
            return id;
        }
        var here = Video360(p.Source.Id, "VID_here.insv");
        File.WriteAllText(Path.Combine(p.Lib.MediaDir, "VID_here.insv"), "");
        var away = Video360(cloud.Id, "VID_away.insv");
        p.Photo("IMG_round.insp", At(2024, 2, 1), p.Eva);

        // The one in the cloud too: only the shot's part of it is read when its view is made.
        var plan = p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva], MomentSeconds = 30 });
        Assert.Equal([here, away], plan.Shots.Select(s => s.Item.Id).Order());
        var shot = plan.Shots.Single(s => s.Item.Id == here);
        Assert.True(shot.Is360);
        Assert.NotNull(shot.Track);
        // Seen far away (8 % of the height): in a 360 video the view zooms to her.
        Assert.InRange(shot.LengthMs, 9000, 12000);
        Assert.Equal(1, plan.LeftOut360);
    }

    [Fact]
    public void WithNobodyChosenA360VideoFollowsAlsoPeopleWithoutAName()
    {
        using var p = new People();
        long Video360(string name, int peopleVersion, params (long? Person, int FromMs, int ToMs)[] tracks)
        {
            File.WriteAllText(Path.Combine(p.Lib.MediaDir, name), "");
            using var c = p.Lib.Db.Open();
            var id = c.ExecuteScalar<long>("""
                INSERT INTO media(source_id, rel_path, kind, size, mtime, taken_at, duration_ms, people_version) VALUES(@source, @name, 2, 1, 1, @at, 60000, @peopleVersion) RETURNING id
                """, new { source = p.Source.Id, name, at = At(2024, 2, 1), peopleVersion });
            foreach (var (person, from, to) in tracks)
            {
                var track = c.ExecuteScalar<long>("""
                    INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, embedding, person_id) VALUES(@id, @from, 2, 0.5, 0.4, 0.03, 0.08, 1, 1, x'00', @person) RETURNING id
                    """, new { id, from, person });
                c.Execute("UPDATE detection SET track=@track WHERE id=@track", new { track });
                for (var t = from; t <= to; t += 1000)
                    c.Execute("INSERT INTO track_box(media_id, track, time_ms, x, y, w, h) VALUES(@id, @track, @t, 0.5, 0.4, 0.03, 0.08)", new { id, track, t });
            }
            return id;
        }
        var group = Video360("VID_group.insv", 6, (null, 10_000, 20_000), (null, 30_000, 32_000));
        var named = Video360("VID_named.insv", 6, (p.Eva, 10_000, 20_000), (null, 10_000, 20_000));
        var waiting = Video360("VID_waiting.insv", 0);

        var plan = p.Builder.Build(new MemoriesOptions { Length = MemoriesLength.Everything, MomentSeconds = 30 });
        // Somebody without a name seen ten seconds is followed; the one seen two seconds passed by.
        var followed = plan.Shots.Single(s => s.Item.Id == group);
        Assert.NotNull(followed.Track);
        Assert.Empty(followed.PersonIds);
        Assert.InRange(followed.StartMs, 9000, 10_000);
        // At the same time as Eva: she is followed (the seconds once).
        Assert.Equal([p.Eva], Assert.Single(plan.Shots, s => s.Item.Id == named).PersonIds);
        // Not looked for people yet: a view ahead, and said.
        var ahead = Assert.Single(plan.Shots, s => s.Item.Id == waiting);
        Assert.Null(ahead.Track);
        Assert.Equal((1, 1), (plan.NotLooked360, plan.Nameless360));

        // With somebody chosen only they are followed.
        Assert.Equal([named], p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva] }).Shots.Select(s => s.Item.Id));
    }

    [Fact]
    public void AFileInTheLibraryTwiceShowsOnceAnd360IsLeftOut()
    {
        using var p = new People();
        var cloud = p.Lib.Repo.AddSource(SourceKinds.Cloud, Path.Combine(p.Lib.Root, "cache"), "Store", "nowhere:bucket");
        p.OwnCloudSetup();
        using (var c = p.Lib.Db.Open())
        {
            foreach (var source in new[] { cloud.Id, p.Source.Id })
            {
                var id = c.ExecuteScalar<long>("""
                    INSERT INTO media(source_id, rel_path, kind, size, mtime, quick_hash, taken_at) VALUES(@source, 'twice.jpg', 1, 5, 1, 'abc', 1) RETURNING id
                    """, new { source });
                c.Execute("INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, embedding, person_id) VALUES(@id, 0, 1, 0, 0, 0.2, 0.3, 1, 0.9, x'00', @person)",
                    new { id, person = p.Eva });
            }
        }
        p.Photo("round.insp", At(2020, 1, 1), p.Eva);

        var plan = p.Builder.Build(new MemoriesOptions { PersonIds = [p.Eva] });
        var shot = Assert.Single(plan.Shots);
        Assert.Equal(p.Source.Id, shot.Item.SourceId);
        Assert.Equal(1, plan.LeftOut360);
    }
}
