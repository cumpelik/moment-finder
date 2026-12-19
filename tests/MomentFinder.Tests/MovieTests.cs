using System.Diagnostics;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.Memories;
using MomentFinder.People;
using Clip = MomentFinder.Memories.MovieRenderer.Clip;

namespace MomentFinder.Tests;

/// <summary>A movie made of shots: what ffmpeg is told, and a real one rendered from generated photos and videos.</summary>
[Collection("Cloud")]
public class MovieTests
{
    private static readonly Clip Video = new() { Source = "/v/a.mp4", StartSeconds = 4, Frames = 150, HasAudio = true, Key = "a" };
    private static readonly Clip Photo = new() { Still = true, Source = "/w/photo.jpg", Frames = 120, ZoomIn = false, Cx = 0.4, Cy = 0.6, Key = "p" };

    private static string Filters(List<string> args) => args[args.IndexOf("-filter_complex") + 1];

    [Fact]
    public void AShotIsAtLeastASecondAndWholePictures()
    {
        Assert.Equal(150, MovieRenderer.FramesOf(5000));
        Assert.Equal(361, MovieRenderer.FramesOf(12_040));
        Assert.Equal(30, MovieRenderer.FramesOf(200));
    }

    [Fact]
    public void TheFirstShotFadesInFromBlack()
    {
        var args = MovieRenderer.ShotArgs(null, Video, "out.mov", mapHdr: true);
        var filters = Filters(args);
        Assert.Contains("fade=t=in", filters);
        Assert.DoesNotContain("xfade", filters);
        // From its start, a second more than needed read; all but its last half second written.
        Assert.Equal(["-ss", "4", "-t", "5.5", "-i", "/v/a.mp4"], args.Skip(args.IndexOf("-ss")).Take(6));
        Assert.Equal("135", args[args.IndexOf("-frames:v") + 1]);
        Assert.Contains("atrim=end_sample=216000", filters);
    }

    [Fact]
    public void AShotStartsWithTheFadeOutOfTheOneBefore()
    {
        var args = MovieRenderer.ShotArgs(Video, Photo, "out.mov", mapHdr: true);
        var filters = Filters(args);
        Assert.Contains("[p][c]xfade=transition=fade:duration=0.5:offset=0[v]", filters);
        Assert.Contains("[pa][ca]acrossfade=ns=24000", filters);
        // The video's last half second: from 4 s + 135 pictures on, fifteen pictures.
        Assert.Contains("8.5", args);
        Assert.Contains("trim=end_frame=15", filters);
        // The photo zooms out towards its point, its 105 pictures before its own last half second; it is silent.
        Assert.Contains("zoompan=z='1+0.08-0.08*(on+0)/120':x='(iw-iw/zoom)*0.4':y='(ih-ih/zoom)*0.6':d=105", filters);
        Assert.Contains("anullsrc=r=48000:cl=stereo", args);
        Assert.Equal("105", args[args.IndexOf("-frames:v") + 1]);
    }

    [Fact]
    public void APhotoGoesOnZoomingWhereItStoppedWhileItFadesOut()
    {
        var filters = Filters(MovieRenderer.ShotArgs(Photo, Video, "out.mov", mapHdr: true));
        Assert.Contains("(on+105)/120", filters);
        Assert.Contains(":d=15:", filters);
        var end = MovieRenderer.EndArgs(Photo, "out.mov", mapHdr: true);
        Assert.Contains("fade=t=out", Filters(end));
        Assert.Equal("15", end[end.IndexOf("-frames:v") + 1]);
    }

    [Fact]
    public void AVideoIsTurnedMappedDownAndGivenSilenceAsItNeeds()
    {
        var plain = Filters(MovieRenderer.ShotArgs(null, Video, "out.mov", mapHdr: true));
        Assert.DoesNotContain("transpose", plain);
        Assert.DoesNotContain("tonemap", plain);
        Assert.Contains("[0:a:0]aresample=48000", plain);

        var phone = Video with { Rotation = 90, Hdr = true, HasAudio = false };
        var args = MovieRenderer.ShotArgs(null, phone, "out.mov", mapHdr: true);
        Assert.Contains("transpose=1", Filters(args));
        Assert.Contains("tonemap=tonemap=hable", Filters(args));
        Assert.Contains("anullsrc=r=48000:cl=stereo", args);
        // An ffmpeg without the filters for it leaves the colours as they are rather than failing.
        Assert.DoesNotContain("tonemap", Filters(MovieRenderer.ShotArgs(null, phone, "out.mov", mapHdr: false)));
    }

    [Fact]
    public void TheMusicCoversTheMovieAndGivesWayToTheVideosOwnSound()
    {
        (string, double)[] music = [("a.mp3", 40), ("b.mp3", 30)];
        Assert.Equal(["a.mp3"], MovieRenderer.Pieces(music, 35));
        Assert.Equal(["a.mp3", "b.mp3", "a.mp3"], MovieRenderer.Pieces(music, 100));
        Assert.Empty(MovieRenderer.Pieces([], 100));

        var with = MovieRenderer.JoinArgs("shots.txt", ["a.mp3", "b.mp3"], 60, "out.mp4", [(10, 20)], 75);
        var filters = Filters(with);
        Assert.Contains("[m0][m1]concat=n=2:v=0:a=1,atrim=duration=60", filters);
        // The balance towards the music: the voices turned down, the music full also under them.
        Assert.Contains("[own]volume=-10dB", filters);
        Assert.Contains("volume='1'", filters);
        // Towards the voices: the music goes down while a video speaks, over half a second.
        var voices = Filters(MovieRenderer.JoinArgs("shots.txt", ["a.mp3"], 60, "out.mp4", [(10, 20)], 25));
        Assert.Contains("[own]volume=0dB", voices);
        Assert.Contains("clip(min((t-10)/0.5,(20-t)/0.5),0,1)", voices);
        // The pictures are never encoded again.
        Assert.Equal("copy", with[with.IndexOf("-c:v") + 1]);
        var without = MovieRenderer.JoinArgs("shots.txt", [], 60, "out.mp4");
        Assert.DoesNotContain("-filter_complex", without);
        Assert.Equal("copy", without[without.IndexOf("-c:v") + 1]);
    }

    /// <summary>Clicks at a tempo (mono, 22 050 a second), every fourth one louder.</summary>
    private static float[] Clicks(double bpm, double seconds, double first = 0.3)
    {
        var samples = new float[(int)(seconds * 22050)];
        var random = new Random(1);
        for (var i = 0; i < samples.Length; i++) samples[i] = (float)(random.NextDouble() - 0.5) * 0.01f;
        var n = 0;
        for (var t = first; t < seconds - 0.1; t += 60 / bpm, n++)
        {
            var at = (int)(t * 22050);
            var loud = n % 4 == 0 ? 0.9 : 0.4;
            for (var i = 0; i < 1500 && at + i < samples.Length; i++)
                samples[at + i] += (float)(loud * Math.Exp(-i / 300.0) * Math.Sin(i * 0.3));
        }
        return samples;
    }

    [Fact]
    public void TheBeatsOfMusicAreFound()
    {
        var beats = Beats.Find(Clicks(120, 30));
        Assert.InRange(beats.Count, 55, 60);
        // On the clicks (0.3 s, then every half second), within a picture.
        Assert.All(beats, b => Assert.InRange(Math.Abs((b.Seconds - 0.3 + 0.25) % 0.5 - 0.25), 0, 0.033));
        // The loud ones start the bars.
        Assert.All(beats.Where(b => b.Downbeat), b => Assert.InRange(Math.Abs((b.Seconds - 0.3 + 1) % 2 - 1), 0, 0.033));
        Assert.InRange(beats.Zip(beats.Skip(1), (a, b) => b.Seconds - a.Seconds).Order().ElementAt(beats.Count / 2), 0.48, 0.52);
        // Silence has no beat to change shots on.
        Assert.Empty(Beats.Find(new float[22050 * 10]));
    }

    [Fact]
    public void TheShotsChangeOnTheBeats()
    {
        // A bar every two seconds from 0, the beats every half second.
        var beats = Enumerable.Range(0, 80).Select(i => new Beat(i * 0.5, 1, i % 4 == 0, i % 2 == 0)).ToList();
        var clips = new List<Clip>
        {
            Photo with { Frames = 100 },
            Video with { Frames = 200, MaxFrames = 210 },
            Video with { Frames = 150, MaxFrames = 150 },
            Photo with { Frames = 90 },
        };
        var timed = MovieRenderer.OnBeats(clips, beats);
        Assert.Equal(clips.Count, timed.Count);
        // Each change (the middle of its fade) on a beat, nothing moved by more than BeatReach.
        var at = 0;
        for (var i = 0; i < timed.Count - 1; i++)
        {
            var change = (at + timed[i].Frames - MovieRenderer.FadeFrames / 2.0) / MovieRenderer.Fps;
            Assert.InRange(Math.Abs(change * 2 - Math.Round(change * 2)), 0, 0.05);
            Assert.InRange(Math.Abs(timed[i].Frames - clips[i].Frames), 0, 36);
            at += timed[i].Frames - MovieRenderer.FadeFrames;
        }
        // The first change was at 3.1 s: it goes to the bar at 4 s rather than to the plain beat at 3 s.
        Assert.InRange((timed[0].Frames - MovieRenderer.FadeFrames / 2.0) / MovieRenderer.Fps, 3.98, 4.03);
        // A video no longer than it has, a view no longer than it was made.
        Assert.True(timed[1].Frames <= 210);
        Assert.True(timed[2].Frames <= 150);
        // The last shot keeps its length; without beats nothing changes.
        Assert.Equal(90, timed[3].Frames);
        Assert.Equal(clips.Select(c => c.Frames), MovieRenderer.OnBeats(clips, []).Select(c => c.Frames));
    }

    // ---- a real movie ----

    private static async Task Ffmpeg(params string[] args)
    {
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var errors = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, errors);
    }

    private static async Task<string> Probe(string file, string entries)
    {
        var psi = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true };
        foreach (var a in new[] { "-v", "error", "-show_entries", entries, "-of", "csv=p=0", file }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return text.Replace("\r", "").Trim();
    }

    /// <summary>A library with two photos (one upright) and two short videos (one without sound, one of another shape and rate).</summary>
    private static async Task<(TestLibrary Lib, MovieSpec Spec)> LibraryAsync()
    {
        var lib = new TestLibrary();
        lib.AddPhoto("a.jpg", 640, 480, "red");
        lib.AddPhoto("b.jpg", 300, 600, "blue");
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25:duration=4", "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
            "-pix_fmt", "yuv420p", "-shortest", Path.Combine(lib.MediaDir, "c.mp4"));
        await Ffmpeg("-f", "lavfi", "-i", "testsrc=size=360x640:rate=30:duration=3", "-pix_fmt", "yuv420p", Path.Combine(lib.MediaDir, "d.mp4"));
        await lib.ScanAsync(lib.AddSource());
        var id = lib.Repo.Query(new MediaFilter()).ToDictionary(i => i.RelPath, i => i.Id);
        var spec = new MovieSpec
        {
            Shots =
            [
                new MovieShot(id["a.jpg"], 0, 2000, false), new MovieShot(id["c.mp4"], 500, 3000, true),
                new MovieShot(id["b.jpg"], 0, 1500, false), new MovieShot(id["d.mp4"], 0, 2000, true),
            ],
        };
        return (lib, spec);
    }

    private static MovieRenderer Renderer(TestLibrary lib) => new(lib.Repo, new PeopleRepository(lib.Db));

    [Fact]
    public async Task AMovieOfPhotosAndVideosIsExactlyAsLongAsItsShots()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        var (lib, spec) = await LibraryAsync();
        using var _ = lib;
        var music = Path.Combine(lib.Root, "music");
        Directory.CreateDirectory(music);
        await Ffmpeg("-f", "lavfi", "-i", "sine=frequency=220:duration=6", Path.Combine(music, "song.wav"));
        var title = Path.Combine(lib.Root, "title.png");
        await Ffmpeg("-f", "lavfi", "-i", "color=c=navy:s=1920x1080", "-frames:v", "1", title);
        var outFile = Path.Combine(lib.Root, "out", "movie.mp4");
        var work = Path.Combine(lib.Root, "work");
        var steps = new List<MovieProgress>();

        var result = await Renderer(lib).RenderAsync(spec with { TitleImage = title, MusicFolder = music, Seed = 1 }, outFile, work,
            new Said(steps.Add), ct);

        Assert.Empty(result.LeftOut);
        // The title 3.5 s and the shots 2 + 2.5 + 1.5 + 2 s, each of the four joins taking half a second: 9.5 s.
        Assert.Equal(9.5, result.Seconds, 3);
        Assert.Equal("h264,1920,1080,30/1,285", await Probe(outFile, "stream=codec_name,width,height,r_frame_rate,nb_frames:stream_tags=") is var v ? v.Split('\n')[0] : "");
        Assert.StartsWith("aac", (await Probe(outFile, "stream=codec_name")).Split('\n')[1]);
        Assert.Equal(9.5, double.Parse(await Probe(outFile, "format=duration"), System.Globalization.CultureInfo.InvariantCulture), 1);
        // The steps were said in their order, and the pieces are gone once it is done.
        Assert.Equal(steps.Where(s => s.Total > 0).Select(s => s.Done).Order(), steps.Where(s => s.Total > 0).Select(s => s.Done));
        Assert.Equal(steps[^1].Total, steps[^1].Done);
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public async Task ACamcordersInterlacedVideoAndAPhonesHdrVideoGoIn()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipUnless(await FFmpeg.HasEncoderAsync("libx265", ct) && await FFmpeg.HasEncoderAsync("mpeg2video", ct) && await FFmpeg.HasFilterAsync("zscale", ct),
            "this ffmpeg cannot make the test videos");
        using var lib = new TestLibrary();
        // Interlaced, 1440 x 1080 with pixels a third wider than tall, as AVCHD camcorders store 16:9.
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=1440x1080:rate=50:duration=2", "-vf", "tinterlace=interleave_top,setsar=4/3,fieldorder=tff",
            "-c:v", "mpeg2video", "-flags", "+ildct+ilme", "-b:v", "8M", "-f", "mpegts", Path.Combine(lib.MediaDir, "cam.mts"));
        // Ten bit HDR as a phone films it. The colours are told to the encoder itself: with ffmpeg 8 (the build
        // server) the -color_trc options alone did not get into the file.
        await Ffmpeg("-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=2", "-pix_fmt", "yuv420p10le", "-c:v", "libx265", "-preset", "ultrafast",
            "-x265-params", "log-level=error:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc",
            "-color_primaries", "bt2020", "-color_trc", "smpte2084", "-colorspace", "bt2020nc", Path.Combine(lib.MediaDir, "phone.mp4"));
        await lib.ScanAsync(lib.AddSource());
        var id = lib.Repo.Query(new MediaFilter()).ToDictionary(i => i.RelPath, i => i.Id);
        Assert.True((await FFmpeg.StreamInfoAsync(Path.Combine(lib.MediaDir, "phone.mp4"), ct))!.IsHdr);
        Assert.False((await FFmpeg.StreamInfoAsync(Path.Combine(lib.MediaDir, "cam.mts"), ct))!.IsHdr);
        var outFile = Path.Combine(lib.Root, "movie.mp4");

        var result = await Renderer(lib).RenderAsync(new MovieSpec { Shots = [new MovieShot(id["cam.mts"], 0, 1500, true), new MovieShot(id["phone.mp4"], 0, 1500, true)] },
            outFile, Path.Combine(lib.Root, "work"), null, ct);

        Assert.Empty(result.LeftOut);
        Assert.Equal("h264,1920,1080,yuv420p,bt709,75", await Probe(outFile, "stream=codec_name,width,height,pix_fmt,color_transfer,nb_frames") is var v ? v.Split('\n')[0] : "");
    }

    [Fact]
    public async Task AnInterruptedMovieGoesOnWithTheShotsItHas()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        var (lib, spec) = await LibraryAsync();
        using var _ = lib;
        var outFile = Path.Combine(lib.Root, "movie.mp4");
        var work = Path.Combine(lib.Root, "work");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Stopped when the third shot starts.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Renderer(lib).RenderAsync(spec, outFile, work,
            new Said(p => { if (p.Done == 2) stop.Cancel(); }), stop.Token));
        Assert.False(File.Exists(outFile));
        var made = Directory.GetFiles(work, "shot_*.mov").ToDictionary(f => f, File.GetLastWriteTimeUtc);
        Assert.Equal(2, made.Count);

        // The second run renders only what is missing: the two files are as they were when the third one starts.
        var untouched = false;
        await Renderer(lib).RenderAsync(spec, outFile, work, new Said(p =>
        {
            if (p.Done == 2 && p.Total > 0) untouched = made.All(m => File.GetLastWriteTimeUtc(m.Key) == m.Value);
        }), ct);
        Assert.True(untouched);
        Assert.True(new FileInfo(outFile).Length > 0);
    }

    [Fact]
    public async Task AFileThatIsGoneIsLeftOutAndSaid()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        var (lib, spec) = await LibraryAsync();
        using var _ = lib;
        File.Delete(Path.Combine(lib.MediaDir, "c.mp4"));
        File.WriteAllText(Path.Combine(lib.MediaDir, "b.jpg"), "not a picture");
        var outFile = Path.Combine(lib.Root, "movie.mp4");

        var result = await Renderer(lib).RenderAsync(spec, outFile, Path.Combine(lib.Root, "work"), null, ct);
        Assert.Equal(2, result.LeftOut.Count);
        Assert.Contains(result.LeftOut, l => l.StartsWith("c.mp4"));
        Assert.Contains(result.LeftOut, l => l.StartsWith("b.jpg"));
        // The photo of 2 s and the video of 2 s, one join.
        Assert.Equal(3.5, result.Seconds, 3);

        // Nothing left to show: said as the reason, no file.
        File.Delete(Path.Combine(lib.MediaDir, "a.jpg"));
        File.Delete(Path.Combine(lib.MediaDir, "d.mp4"));
        var none = Path.Combine(lib.Root, "none.mp4");
        var e = await Assert.ThrowsAsync<MovieException>(() => Renderer(lib).RenderAsync(spec, none, Path.Combine(lib.Root, "work2"), null, ct));
        Assert.Contains("could be opened", e.Message);
        Assert.False(File.Exists(none));
    }

    [Fact]
    public async Task AMovieIsAJobThatSaysHowItWent()
    {
        Assert.SkipUnless(FFmpeg.IsAvailable, "ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        var (lib, spec) = await LibraryAsync();
        using var _ = lib;
        using var jobs = new MovieJobs(lib.Paths, lib.Db, Renderer(lib)) { Log = new ActivityLog(lib.Db) };
        var changes = 0;
        jobs.Changed += () => Interlocked.Increment(ref changes);
        var outFile = Path.Combine(lib.Root, "trip.mp4");

        var id = jobs.Add("Trip", spec with { Shots = spec.Shots.Take(2).ToList() }, outFile);
        Assert.Equal(MovieStates.Waiting, jobs.Get(id)!.State);
        await jobs.RunAsync(id, ct);
        var done = jobs.Get(id)!;
        Assert.Equal(MovieStates.Done, done.State);
        Assert.Equal(done.Total, done.Done);
        Assert.Null(done.Message);
        Assert.True(File.Exists(outFile));
        Assert.True(changes >= 3);
        Assert.Contains("trip.mp4", jobs.Log.Recent(1).Single().Title);

        // One that cannot be made says why and can be tried again.
        var bad = jobs.Add("Nothing", new MovieSpec(), Path.Combine(lib.Root, "nothing.mp4"));
        await jobs.RunAsync(bad, ct);
        Assert.Equal(MovieStates.Failed, jobs.Get(bad)!.State);
        Assert.Contains("nothing to make", jobs.Get(bad)!.Message);
        Assert.True(jobs.Log.Recent(1).Single().Problem);
        jobs.Retry(bad);
        Assert.Equal(MovieStates.Waiting, jobs.Get(bad)!.State);
        jobs.Remove(bad);
        Assert.Null(jobs.Get(bad));
    }

    private sealed class Said(Action<MovieProgress> say) : IProgress<MovieProgress>
    {
        public void Report(MovieProgress value) => say(value);
    }
}
