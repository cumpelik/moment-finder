using System.Diagnostics;
using Dapper;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.Memories;
using MomentFinder.People;

namespace MomentFinder.Tests;

/// <summary>A view that follows people through a 360 video: where it looks, how wide, how smoothly, and the picture it makes.</summary>
[Collection("Cloud")]
public class Follow360Tests
{
    /// <summary>A path of a person: their box (degrees: yaw and pitch of the middle, width, height) once a second.</summary>
    private static Follow360.PersonPath Person(long track, params (int Ms, double Yaw, double Pitch, double W, double H)[] at) =>
        new(at.Select(a => new TrackBox(track, a.Ms, (float)((a.Yaw / 360 + 0.5) - a.W / 720), (float)((0.5 - a.Pitch / 180) - a.H / 360),
            (float)(a.W / 360), (float)(a.H / 180))).ToList());

    [Fact]
    public void BetweenTwoSightsThePersonMovesEvenlyAlsoAcrossTheBack()
    {
        var path = Person(1, (0, 170, 0, 10, 20), (2000, -170, 0, 10, 20)).Boxes;
        var middle = Follow360.Where(path, 1000, 1000, 4000)!.Value;
        // Across 180 degrees (behind the camera), not back around through the front.
        Assert.InRange(Math.Abs(Follow360.Turn(middle.Yaw - 180)), 0, 0.5);
        Assert.Equal(20, middle.H, 3);
        // Lost for long between two sights: not made up.
        var gap = Person(1, (0, 0, 0, 10, 20), (10_000, 90, 0, 10, 20)).Boxes;
        Assert.Null(Follow360.Where(gap, 5000, 1000, 4000));
        Assert.NotNull(Follow360.Where(gap, 800, 1000, 4000));
        Assert.Null(Follow360.Where(gap, 12_000, 1000, 4000));
    }

    [Fact]
    public void TheViewTurnsAfterTheFollowedPersonSmoothly()
    {
        // A skier passing from ahead to the right side in four seconds.
        var skier = Person(1, Enumerable.Range(0, 6).Select(s => (s * 1000, Math.Min(90.0, s * 22.5), -5.0, 8.0, 18.0)).ToArray());
        var cameras = Follow360.Path([skier], 0, 150, 30, 1000);
        Assert.Equal(150, cameras.Count);
        Assert.InRange(cameras[0].Yaw, -5, 12);
        Assert.InRange(cameras[^1].Yaw, 80, 92);
        // Never a jump: at most a few degrees from one picture to the next.
        for (var i = 1; i < cameras.Count; i++) Assert.InRange(Math.Abs(Follow360.Turn(cameras[i].Yaw - cameras[i - 1].Yaw)), 0, 2);
        // Close enough that the person is about half of the picture's height: 18 degrees tall, a view of about 40 degrees high.
        Assert.InRange(cameras[75].Fov, 60, 72);
    }

    [Fact]
    public void WhoIsTooNearToFitIsSeenFromTheHeadDown()
    {
        // The one holding the camera: a hundred degrees tall, from 40 above the horizon to 60 below.
        var holder = Person(1, (0, 90, -10, 80, 100), (3000, 90, -10, 80, 100));
        var view = Follow360.Path([holder], 0, 60, 30, 1000, lead: 0)[30];
        Assert.Equal(Follow360.MaxFov, view.Fov, 1);
        // The top of the view is a little above their head (not the middle of the jacket in the middle).
        Assert.InRange(view.Pitch + Follow360.VerticalOf(view.Fov) / 2, 42, 50);
        // Somebody who fits stays in the middle.
        var skier = Person(2, (0, 0, -5, 8, 18), (3000, 0, -5, 8, 18));
        Assert.Equal(-5, Follow360.Path([skier], 0, 60, 30, 1000, lead: 0)[30].Pitch, 1);
    }

    [Fact]
    public void OthersNearByComeIntoThePictureOthersFarAwayDoNot()
    {
        var lead = Person(1, (0, 0, 0, 8, 18), (3000, 0, 0, 8, 18));
        var near = Person(2, (0, 30, 0, 8, 18), (3000, 30, 0, 8, 18));
        var far = Person(3, (0, 120, 0, 8, 18), (3000, 120, 0, 8, 18));
        var alone = Follow360.Path([lead, far], 0, 60, 30, 1000, lead: 0)[30];
        var together = Follow360.Path([lead, near, far], 0, 60, 30, 1000, lead: 0)[30];
        Assert.InRange(alone.Yaw, -1, 1);
        // Turned towards the other one, so both are in it.
        Assert.InRange(together.Yaw, 5, 20);
        Assert.True(together.Fov >= alone.Fov - 0.5);
        Assert.True(together.Fov / 2 > Math.Abs(30 - together.Yaw) + 4);
        // Further apart, the view widens to keep both.
        var wider = Person(2, (0, 38, 0, 8, 18), (3000, 38, 0, 8, 18));
        var both = Follow360.Path([lead, wider], 0, 60, 30, 1000, lead: 0)[30];
        Assert.True(both.Fov > alone.Fov + 5);
        Assert.True(both.Fov / 2 > Math.Abs(both.Yaw) + 4);
    }

    [Fact]
    public void ABigPersonGetsTheWidestViewAndNobodyGivesTheViewAhead()
    {
        var holder = Person(1, (0, 180, -40, 60, 80), (2000, 180, -40, 60, 80));
        Assert.Equal(Follow360.MaxFov, Follow360.Path([holder], 0, 30, 30, 1000)[15].Fov, 3);
        Assert.All(Follow360.Path([], 0, 30, 30, 1000), c => Assert.Equal(Follow360.Ahead, c));
    }

    // ---- the picture ----

    [Fact]
    public void TheTwoLensesAreBroughtToOneBrightness()
    {
        // Lens 0 brighter than lens 1 where both see the same: both go to the middle.
        var tables = Cut360.Matching([120, 128, 130, 100, 128, 124]);
        Assert.InRange(tables[0][120], 109, 111);
        Assert.InRange(tables[3][100], 109, 111);
        Assert.Equal(128, tables[1][128]);
        Assert.Equal(127, tables[2][130]);
        Assert.Equal(127, tables[5][124]);
        // A difference too big for two lenses (something close to the camera on the seam): moved only a little.
        var far = Cut360.Matching([200, 128, 128, 60, 128, 128]);
        Assert.InRange(far[0][200], 175, 180);
        Assert.InRange(far[3][60], 66, 68);
    }

    [Fact]
    public void ThePictureTimeIsReadFromShowinfo()
    {
        Assert.Equal(0.48, Cut360.PictureTime(
            "[Parsed_showinfo_1 @ 0x7649] n:  12 pts:  12000 pts_time:0.48    duration:   1000 duration_time:0.04    fmt:yuv420p"));
        Assert.Equal(0, Cut360.PictureTime("[Parsed_showinfo_1 @ 0x7649] n:   0 pts:      0 pts_time:0       duration:      1"));
        Assert.Null(Cut360.PictureTime("[Parsed_showinfo_1 @ 0x7649] config in time_base: 1/25, frame_rate: 25/1"));
        Assert.Null(Cut360.PictureTime("[Parsed_showinfo_1 @ 0x7649] color_range:unknown color_space:unknown"));
        Assert.Null(Cut360.PictureTime("Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'VID_1.insv':"));
    }

    private static async Task Ffmpeg(params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var errors = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, errors);
    }

    /// <summary>A stand-in for a 360 original: two square video streams, the front lens red, the back lens blue, with sound.</summary>
    private static Task Dual(string file, int seconds = 3) => Ffmpeg(
        "-f", "lavfi", "-i", $"color=c=red:s=320x320:r=25:d={seconds}", "-f", "lavfi", "-i", $"color=c=blue:s=320x320:r=25:d={seconds}",
        "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
        "-map", "0:v", "-map", "1:v", "-map", "2:a", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-f", "mp4", file);

    /// <summary>The average colour (r, g, b) of one picture of a video.</summary>
    private static async Task<(int R, int G, int B)> Colour(string file, double at)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-ss", at.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", file,
                     "-frames:v", "1", "-vf", "scale=16:9", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var memory = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(memory);
        await p.WaitForExitAsync();
        var bytes = memory.ToArray();
        Assert.Equal(16 * 9 * 3, bytes.Length);
        return ((int)bytes.Where((_, i) => i % 3 == 0).Average(b => b), (int)bytes.Where((_, i) => i % 3 == 1).Average(b => b),
            (int)bytes.Where((_, i) => i % 3 == 2).Average(b => b));
    }

    [Fact]
    public async Task TheViewLooksThroughTheRightLens()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        var file = Path.Combine(lib.MediaDir, "VID_1.insv");
        await Dual(file);
        var source = await Cut360.OriginalAsync(file, ct);
        Assert.NotNull(source);
        Assert.True(source.Lenses);
        Assert.True(source.HasAudio);

        // Ahead, then turned to look behind.
        var ahead = Enumerable.Repeat(new Camera(0, 0, 70), 30).ToList();
        var behind = Enumerable.Repeat(new Camera(180, 0, 70), 30).ToList();
        Assert.Equal(0, Cut360.OneLens(source, 0, ahead));
        Assert.Equal(1, Cut360.OneLens(source, 0, behind));
        // To the side the view sees both lenses.
        Assert.Null(Cut360.OneLens(source, 0, Enumerable.Repeat(new Camera(90, 0, 70), 30).ToList()));

        foreach (var (name, cameras, red) in new[] { ("ahead", ahead, true), ("behind", behind, false),
                     ("turning", Enumerable.Range(0, 60).Select(i => new Camera(i * 3, 0, 70)).ToList(), false) })
        {
            var outFile = Path.Combine(lib.Root, name + ".mp4");
            var (ok, errors) = await Cut360.RenderAsync(source, 0.5, cameras, outFile, null, ct);
            Assert.True(ok, errors);
            var (r, _, b) = await Colour(outFile, cameras.Count / 30.0 - 0.1);
            Assert.True(red ? r > 200 && b < 60 : b > 200 && r < 60, $"{name}: {r} {b}");
        }
    }

    [Fact]
    public async Task AMovieFollowsThePersonOfA360Video()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        await Dual(Path.Combine(lib.MediaDir, "VID_1.insv"), 4);
        await lib.ScanAsync(lib.AddSource());
        var item = Assert.Single(lib.Repo.Query(new MediaFilter()));
        var people = new PeopleRepository(lib.Db);
        var eva = people.CreatePerson("Eva").Id;
        // Eva is behind the camera the whole time.
        using (var c = lib.Db.Open())
        {
            var track = c.ExecuteScalar<long>("""
                INSERT INTO detection(media_id, time_ms, kind, x, y, w, h, score, quality, embedding, person_id) VALUES(@id, 0, 2, 0.97, 0.4, 0.04, 0.1, 1, 1, x'00', @eva) RETURNING id
                """, new { id = item.Id, eva });
            c.Execute("UPDATE detection SET track=@track WHERE id=@track", new { track });
            for (var t = 0; t <= 4000; t += 1000)
                c.Execute("INSERT INTO track_box(media_id, track, time_ms, x, y, w, h) VALUES(@id, @track, @t, 0.97, 0.4, 0.04, 0.1)", new { id = item.Id, track, t });
        }
        var plan = new MemoriesBuilder(lib.Repo, people).Build(new MemoriesOptions());
        var shot = Assert.Single(plan.Shots);
        Assert.True(shot.Is360);
        Assert.Equal([eva], shot.PersonIds);

        var outFile = Path.Combine(lib.Root, "movie.mp4");
        var result = await new MovieRenderer(lib.Repo, people).RenderAsync(MovieSpec.Of(plan.Shots), outFile, Path.Combine(lib.Root, "work"), null, ct);
        Assert.Empty(result.LeftOut);
        // Looking at her, behind the camera: the back lens.
        var (r, _, b) = await Colour(outFile, 2);
        Assert.True(b > 150 && r < 80, $"{r} {b}");
    }
}
