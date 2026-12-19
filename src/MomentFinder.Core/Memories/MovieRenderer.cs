using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.People;

namespace MomentFinder.Memories;

/// <summary>One shot of a movie: a photo for its length, or a part of a video.</summary>
/// <param name="Track">A 360 video: the path of the person the view follows (null: whoever of PersonIds is there).</param>
public sealed record MovieShot(long MediaId, int StartMs, int EndMs, bool IsVideo, long? Track = null, IReadOnlyList<long>? PersonIds = null)
{
    public static MovieShot Of(Shot s) => new(s.Item.Id, s.StartMs, s.EndMs, s.IsVideo, s.Track, s.PersonIds);
}

/// <summary>What a movie is made of: the shots in their order, the picture it opens with, and where its music is taken from.</summary>
public sealed record MovieSpec
{
    public string Title { get; init; } = "";
    /// <summary>A picture (16:9) shown as the first shot: the title, made by the application. None: the movie starts with its first shot.</summary>
    public string? TitleImage { get; init; }
    public List<MovieShot> Shots { get; init; } = [];
    /// <summary>A folder with music; pieces of it play under the whole movie, quieter under the videos' own sound.</summary>
    public string? MusicFolder { get; init; }
    /// <summary>Which pieces of the music are taken (the same number: the same ones).</summary>
    public int Seed { get; init; }
    /// <summary>A 360 video only in the cloud is downloaded for it (otherwise it is left out, said why).</summary>
    public bool Prepare360 { get; init; }
    /// <summary>Music against the videos' own sound (MusicBalance).</summary>
    public int MusicBalance { get; init; } = Memories.MusicBalance.Default;

    public static MovieSpec Of(IEnumerable<Shot> shots) =>
        new() { Shots = shots.Select(MovieShot.Of).ToList() };
}

/// <summary>How far a movie is: steps done of all, and what is being done.</summary>
public sealed record MovieProgress(int Done, int Total, string Text);

/// <summary>What a finished movie is like: how long, and which shots could not be put in.</summary>
public sealed record MovieResult(double Seconds, IReadOnlyList<string> LeftOut);

/// <summary>The movie cannot be made as things are; the message says why in the user's words.</summary>
public sealed class MovieException(string message) : Exception(message);

/// <summary>
/// Makes a movie file out of shots: 1920 x 1080, 30 pictures a second, H.264 with AAC sound in an MP4 that plays
/// anywhere. Photos zoom slowly (towards the named person on them), shots fade into each other for half a
/// second, upright pictures stand on a blurred copy of themselves, the videos keep their sound, and music from
/// a folder plays under it all, quieter while a video has its own sound.
///
/// Each shot is rendered by one ffmpeg run into a file of its own (the fade from the shot before it included, the
/// last half second left for the next one), with exactly as many pictures and sound samples as its length, so
/// the files join without a re-encode and without drifting; a last run mixes the music in. A run that was
/// interrupted goes on with the shots already rendered.
/// </summary>
public sealed class MovieRenderer(MediaRepository repo, PeopleRepository people)
{
    public const int Width = 1920, Height = 1080, Fps = 30;
    /// <summary>Shots fade into each other for this long.</summary>
    public const int FadeFrames = 15;
    private const int SampleRate = 48000;
    private const int SamplesPerFrame = SampleRate / Fps;
    private const int FadeSamples = FadeFrames * SamplesPerFrame;
    /// <summary>How much a photo grows (or shrinks) over its time.</summary>
    private const double Zoom = 0.08;
    /// <summary>The title stays this long.</summary>
    private const int TitleFrames = 105;
    /// <summary>The picture a photo is zoomed on: a 4K canvas, enlarged once more so the slow zoom moves by a third of a pixel.</summary>
    public const int CanvasWidth = 3840, CanvasHeight = 2160;
    private const int ZoomWidth = Width * 3, ZoomHeight = Height * 3;
    /// <summary>Changed when the look of a rendered shot changes: shots rendered before are made again.</summary>
    private const string Look = "2";

    /// <summary>Videos of these kinds are cut straight from the cloud; the others (a camcorder's stream) are fetched whole first.</summary>
    private static readonly HashSet<string> Streamable = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".m4v" };
    public static readonly HashSet<string> MusicTypes = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wav", ".wma" };

    /// <summary>The views of 360 videos kept for the whole library; null: made for each movie in its own folder.</summary>
    public Views360? Views { get; init; }

    /// <summary>The address a video in the cloud can be read from as it is cut (CloudStreams); none: fetched whole.</summary>
    public Func<MediaItem, CancellationToken, Task<string?>>? VideoStream { get; init; }

    /// <summary>A shot as ffmpeg gets it.</summary>
    internal sealed record Clip
    {
        /// <summary>A picture that zooms slowly (a photo on its canvas, the title); otherwise a part of a video.</summary>
        public bool Still { get; init; }
        /// <summary>The video's file or address; a still's canvas picture.</summary>
        public string Source { get; init; } = "";
        public double StartSeconds { get; init; }
        /// <summary>The whole length; its last FadeFrames are the fade into the next shot.</summary>
        public int Frames { get; init; }
        /// <summary>The longest it can be (a video has only so much after its start); null: any length (a still).</summary>
        public int? MaxFrames { get; init; }
        public bool HasAudio { get; init; }
        public bool Hdr { get; init; }
        /// <summary>How the user turned the video (0, 90, 180, 270).</summary>
        public int Rotation { get; init; }
        public bool ZoomIn { get; init; } = true;
        /// <summary>Where the zoom goes, in parts of the canvas.</summary>
        public double Cx { get; init; } = 0.5;
        public double Cy { get; init; } = 0.5;
        /// <summary>The picture the movie opens with, not one of its shots.</summary>
        public bool Title { get; init; }
        /// <summary>What the rendered shot depends on: the same key gives the same pictures.</summary>
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
    }

    public async Task<MovieResult> RenderAsync(MovieSpec spec, string outFile, string workDir, IProgress<MovieProgress>? progress, CancellationToken ct)
    {
        if (!FFmpeg.IsAvailable) throw new MovieException("Making a video needs ffmpeg, and it is not installed.");
        if (!await FFmpeg.HasEncoderAsync("libx264", ct)) throw new MovieException("This ffmpeg cannot write H.264 video (it has no libx264).");
        if (spec.Shots.Count == 0) throw new MovieException("There is nothing to make a video of.");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outFile))!);
        var mapHdr = await FFmpeg.HasFilterAsync("zscale", ct) && await FFmpeg.HasFilterAsync("tonemap", ct);

        // The files first: what is not there or does not open is left out and said, the movie is made of the rest.
        var clips = new List<Clip>();
        var leftOut = new List<string>();
        if (spec.TitleImage is { } title && File.Exists(title))
            clips.Add(new Clip { Still = true, Title = true, Source = title, Frames = TitleFrames, Key = "title:" + Hash(await File.ReadAllBytesAsync(title, ct)), Name = "the title" });
        var items = repo.Get(spec.Shots.Select(s => s.MediaId).Distinct().ToList());
        // The views of 360 videos take the longest: each is a step of its own, the others are quick.
        var count360 = spec.Shots.Count(s => s.IsVideo && items.TryGetValue(s.MediaId, out var v) && Fisheye360.IsDualFisheye(v.RelPath));
        var steps = count360 + spec.Shots.Count + clips.Count + 2;
        // Made once and kept (the show made some of them already), or for this movie alone.
        var views = Views ?? new Views360(people, Path.Combine(workDir, "views360"));
        var viewsDone = 0;
        for (var i = 0; i < spec.Shots.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var shot = spec.Shots[i];
            if (!items.TryGetValue(shot.MediaId, out var item))
            {
                leftOut.Add($"a shot that is no longer in the library");
                continue;
            }
            var is360 = shot.IsVideo && Fisheye360.IsDualFisheye(item.RelPath);
            progress?.Report(new MovieProgress(viewsDone, steps, is360
                ? $"Following {views.Who(shot)} in the 360 video {item.FileName} ({viewsDone + 1} of {count360})"
                : $"Getting the files ready: {i + 1} of {spec.Shots.Count}"));
            try
            {
                clips.Add(is360
                    ? await ViewClipAsync(item, shot, spec.Prepare360, views,
                        text => progress?.Report(new MovieProgress(viewsDone, steps, $"{text} ({viewsDone + 1} of {count360})")), ct)
                    : shot.IsVideo ? await VideoClipAsync(item, shot, ct) : await PhotoClipAsync(item, shot, clips.Count, workDir, ct));
            }
            catch (Exception e) when (e is MovieException or IOException or RcloneException or MagickException or UnauthorizedAccessException)
            {
                leftOut.Add($"{item.FileName} ({(e is MovieException ? e.Message : "it does not open")})");
            }
            if (is360) viewsDone++;
        }
        if (clips.All(c => c.Title))
            throw new MovieException("None of the photos and videos could be opened: " + string.Join(", ", leftOut.Take(3)));

        // The music, and the shots changing on its beats.
        var music = new List<(string File, double Seconds)>();
        if (spec.MusicFolder is { Length: > 0 } folder)
        {
            var estimate = (clips.Sum(c => c.Frames - FadeFrames) + FadeFrames) / (double)Fps;
            // A little more than needed: the shots on the beats make the movie a little longer or shorter.
            var needed = estimate * 1.1 + 10;
            music = await MusicAsync(folder, needed, spec.Seed, ct);
            progress?.Report(new MovieProgress(count360, count360 + clips.Count + 2, "Listening to the beat of the music"));
            var beats = new List<Beat>();
            var offset = 0.0;
            foreach (var (file, length) in music)
            {
                if (offset >= needed) break;
                beats.AddRange((await Beats.OfAsync(file, Math.Min(length, needed - offset), ct)).Select(b => b with { Seconds = b.Seconds + offset }));
                offset += length;
            }
            clips = OnBeats(clips, beats);
        }

        // One file a shot, then the half second that fades out at the end.
        var total = count360 + clips.Count + 2;
        var files = new List<string>();
        for (var i = 0; i <= clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var prev = i > 0 ? clips[i - 1] : null;
            var cur = i < clips.Count ? clips[i] : null;
            progress?.Report(new MovieProgress(count360 + i, total, cur == null ? "The end" : $"Shot {i + 1} of {clips.Count}: {cur.Name}"));
            var file = Path.Combine(workDir, $"shot_{i:D4}_{Hash(Encoding.UTF8.GetBytes($"{Look}|{prev?.Key}|{prev?.Frames}|{cur?.Key}|{cur?.Frames}"))}.mov");
            files.Add(file);
            if (File.Exists(file)) continue;
            var part = file + ".part";
            var args = cur == null ? EndArgs(prev!, part, mapHdr) : ShotArgs(prev, cur, part, mapHdr);
            var (code, errors) = await FFmpeg.RunFfmpegAsync(args, ct);
            if (code != 0 || !File.Exists(part))
            {
                TryDelete(part);
                throw new MovieException($"{(cur ?? prev!).Name} could not be put into the video: {LastLine(errors)}");
            }
            File.Move(part, file, true);
        }

        // Joined as they are, with the music under them.
        progress?.Report(new MovieProgress(total - 1, total, "Putting it together"));
        var seconds = (clips.Sum(c => c.Frames - FadeFrames) + FadeFrames) / (double)Fps;
        var list = Path.Combine(workDir, "shots.txt");
        await File.WriteAllLinesAsync(list, new[] { "ffconcat version 1.0" }.Concat(files.Select(f => $"file '{f.Replace("'", "'\\''")}'")), ct);
        var whole = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outFile))!, Path.GetFileNameWithoutExtension(outFile) + ".part.mp4");
        int done;
        string said;
        try
        {
            (done, said) = await FFmpeg.RunFfmpegAsync(JoinArgs(list, music.Select(m => m.File).ToList(), seconds, whole, Voices(clips), spec.MusicBalance), ct);
        }
        catch (OperationCanceledException)
        {
            // Nothing half written is left beside the user's videos.
            TryDelete(whole);
            throw;
        }
        if (done != 0 || !File.Exists(whole))
        {
            TryDelete(whole);
            throw new MovieException("The video could not be put together: " + LastLine(said));
        }
        File.Move(whole, outFile, true);
        progress?.Report(new MovieProgress(total, total, "Done"));
        try { Directory.Delete(workDir, true); } catch (IOException) { }
        return new MovieResult(seconds, leftOut);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { }
    }

    private static string LastLine(string errors) =>
        errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() is { Length: > 0 } line
            ? line.Length > 300 ? line[..300] : line
            : "ffmpeg gave no reason";

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes), 0, 6).ToLowerInvariant();

    /// <summary>A length in whole pictures: at least a second, so there is something between the two fades.</summary>
    internal static int FramesOf(int ms) => Math.Max(2 * FadeFrames, (int)Math.Round(ms * Fps / 1000.0));

    // ---- the shots' files ----

    private async Task<Clip> VideoClipAsync(MediaItem item, MovieShot shot, CancellationToken ct)
    {
        // On this computer, read from the cloud as it is cut (only that part comes), or fetched whole.
        var source = await Task.Run(() => MediaFiles.LocalNow(item), ct);
        if (source == null && item.Remote != null && VideoStream != null && Streamable.Contains(Path.GetExtension(item.RelPath)))
            source = await VideoStream(item, ct);
        source ??= await MediaFiles.LocalPathAsync(item, ct);
        if (!source.StartsWith("http://", StringComparison.Ordinal) && !File.Exists(source)) throw new MovieException("the file is not there");
        if (await FFmpeg.StreamInfoAsync(source, ct) is not { HasVideo: true } info) throw new MovieException("it does not open");
        return new Clip
        {
            Source = source, StartSeconds = shot.StartMs / 1000.0, Frames = FramesOf(shot.EndMs - shot.StartMs),
            MaxFrames = info.Seconds > 0 ? Math.Max(FramesOf(shot.EndMs - shot.StartMs), (int)((info.Seconds - shot.StartMs / 1000.0) * Fps) - 1) : null,
            HasAudio = info.HasAudio, Hdr = info.IsHdr, Rotation = item.Rotation,
            Key = $"video:{item.Id}:{item.Size}:{item.Mtime}:{shot.StartMs}:{shot.EndMs}:{item.Rotation}", Name = item.FileName,
        };
    }

    /// <summary>A shot of a 360 video: its view (Views360), then treated like any other video.</summary>
    private async Task<Clip> ViewClipAsync(MediaItem item, MovieShot shot, bool prepare, Views360 views, Action<string> said, CancellationToken ct)
    {
        var file = await views.GetAsync(item, shot, prepare, said, ct);
        var info = await FFmpeg.StreamInfoAsync(file, ct);
        return new Clip
        {
            // The view is made for its length: it can only be shorter.
            Source = file, StartSeconds = 0, Frames = FramesOf(shot.EndMs - shot.StartMs), MaxFrames = FramesOf(shot.EndMs - shot.StartMs),
            HasAudio = info?.HasAudio ?? false,
            Key = "view:" + Path.GetFileName(file), Name = item.FileName,
        };
    }

    /// <summary>Progress said on the thread that reports it.</summary>
    private sealed class Said<T>(Action<T> say) : IProgress<T>
    {
        public void Report(T value) => say(value);
    }

    private async Task<Clip> PhotoClipAsync(MediaItem item, MovieShot shot, int number, string workDir, CancellationToken ct)
    {
        var source = await MediaFiles.LocalPathAsync(item, ct);
        if (!File.Exists(source)) throw new MovieException("the file is not there");
        var canvas = Path.Combine(workDir, $"photo_{item.Id}_{item.Size}_{item.Mtime}_{item.Rotation}.jpg");
        var placed = await Task.Run(() => MakeCanvas(source, item.Rotation, canvas), ct);
        // The zoom goes to the named person on the photo, when there is one; never far from the middle.
        var (cx, cy) = (0.5, 0.5);
        if (people.MainFace(item.Id) is { } face)
        {
            var (x, y, _, _) = QuarterTurn.ToTurned(item.Rotation, face.X, face.Y, 0, 0);
            cx = Math.Clamp(placed.X + x * placed.W, 0.25, 0.75);
            cy = Math.Clamp(placed.Y + y * placed.H, 0.25, 0.75);
        }
        // In turns towards the picture and away from it.
        var zoomIn = number % 2 == 0;
        return new Clip
        {
            Still = true, Source = canvas, Frames = FramesOf(shot.EndMs - shot.StartMs), ZoomIn = zoomIn, Cx = cx, Cy = cy,
            Key = string.Create(CultureInfo.InvariantCulture, $"photo:{item.Id}:{item.Size}:{item.Mtime}:{item.Rotation}:{shot.EndMs - shot.StartMs}:{zoomIn}:{cx:0.###}:{cy:0.###}"),
            Name = item.FileName,
        };
    }

    /// <summary>
    /// The photo upright on a 16:9 canvas: as big as fits, on a blurred, darker copy of itself where it does not
    /// fill the canvas (an upright photo, a 4:3 one). Says where the photo lies on the canvas, in parts of it.
    /// </summary>
    internal static (double X, double Y, double W, double H) MakeCanvas(string source, int rotation, string outJpeg)
    {
        var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
        // A JPEG of a camera is decoded at half or a quarter when that is still as big as the canvas: much faster.
        settings.SetDefines(new ImageMagick.Formats.JpegReadDefines { Size = new MagickGeometry(CanvasWidth, CanvasHeight) });
        using var photo = new MagickImage(source, settings);
        photo.AutoOrient();
        if (rotation != 0) photo.Rotate(rotation);
        photo.Alpha(AlphaOption.Remove);
        photo.ColorSpace = ColorSpace.sRGB;
        using var canvas = (MagickImage)photo.Clone();
        // The background: the photo filling the canvas, blurred small (fast) and enlarged again.
        canvas.Resize(new MagickGeometry(CanvasWidth / 8, CanvasHeight / 8) { FillArea = true });
        canvas.Crop(CanvasWidth / 8, CanvasHeight / 8, Gravity.Center);
        canvas.ResetPage();
        canvas.GaussianBlur(0, 6);
        canvas.Resize(new MagickGeometry(CanvasWidth, CanvasHeight) { IgnoreAspectRatio = true });
        canvas.BrightnessContrast(new Percentage(-18), new Percentage(-10));
        photo.Resize(new MagickGeometry(CanvasWidth, CanvasHeight));
        canvas.Composite(photo, Gravity.Center, CompositeOperator.Over);
        canvas.Strip();
        canvas.Quality = 93;
        var tmp = outJpeg + ".part";
        canvas.Write(tmp, MagickFormat.Jpeg);
        File.Move(tmp, outJpeg, true);
        var (w, h) = ((double)photo.Width / CanvasWidth, (double)photo.Height / CanvasHeight);
        return ((1 - w) / 2, (1 - h) / 2, w, h);
    }

    // ---- what ffmpeg is told ----

    private static string N(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>The picture and sound every shot's file is written in: the same in all of them, so they join as they are.</summary>
    private static readonly string[] Encoding264 =
    [
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "22", "-maxrate", "12M", "-bufsize", "24M", "-profile:v", "high", "-level", "4.1", "-bf", "0", "-g", "60",
        "-pix_fmt", "yuv420p", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
        "-c:a", "pcm_s16le", "-video_track_timescale", "30000", "-f", "mov",
    ];

    /// <summary>What a shot's file is made from: ffmpeg's inputs, and the filters that turn them into its picture and sound.</summary>
    private sealed class Graph
    {
        public List<string> Inputs { get; } = [];
        public List<string> Filters { get; } = [];
        private int _inputs;

        public int Input(params string[] args)
        {
            Inputs.AddRange(args);
            return _inputs++;
        }

        public int Silence(int frames) =>
            Input("-f", "lavfi", "-t", N((frames + Fps) / (double)Fps), "-i", $"anullsrc=r={SampleRate}:cl=stereo");
    }

    /// <summary>
    /// A part of a clip as a picture stream [label] and a sound stream [label + "a"]: its pictures from first on,
    /// count of them, each with its 1600 samples of sound (silence for a still or a video without sound).
    /// </summary>
    private static void Part(Graph g, Clip clip, int first, int count, string label, bool mapHdr)
    {
        var samples = count * SamplesPerFrame;
        if (clip.Still)
        {
            var picture = g.Input("-i", clip.Source);
            var grown = clip.ZoomIn ? $"1+{N(Zoom)}*(on+{first})/{clip.Frames}" : $"1+{N(Zoom)}-{N(Zoom)}*(on+{first})/{clip.Frames}";
            // Enlarged once, then each picture is a part of it scaled down: steps of a third of a pixel, no jitter.
            g.Filters.Add($"[{picture}:v]scale={ZoomWidth}:{ZoomHeight}:flags=bicubic:out_color_matrix=bt709:out_range=tv,format=yuv420p," +
                          $"zoompan=z='{grown}':x='(iw-iw/zoom)*{N(clip.Cx)}':y='(ih-ih/zoom)*{N(clip.Cy)}':d={count}:s={Width}x{Height}:fps={Fps}," +
                          $"format=yuv420p,setsar=1[{label}]");
            g.Filters.Add($"[{g.Silence(count)}:a]atrim=end_sample={samples}[{label}a]");
            return;
        }
        var start = clip.StartSeconds + first / (double)Fps;
        var video = g.Input("-ss", N(start), "-t", N((count + Fps) / (double)Fps), "-i", clip.Source);
        var turn = clip.Rotation switch { 90 => "transpose=1,", 180 => "hflip,vflip,", 270 => "transpose=2,", _ => "" };
        // Fitted into 1920 x 1080 first (a 4K video is not blurred and mapped at its full size), pixels made square.
        const string fit = "min(1\\,min(1920/(iw*sar)\\,1080/ih))";
        var hdr = clip.Hdr && mapHdr
            ? "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p,"
            : "";
        // Full range (the Motion JPEG of old cameras) becomes the usual video range here, or its blacks would be crushed.
        g.Filters.Add($"[{video}:v]bwdif=mode=send_frame:parity=auto:deint=interlaced,fps={Fps}," +
                      $"scale=w=trunc(iw*sar*{fit}/2)*2:h=trunc(ih*{fit}/2)*2:out_range=tv,setsar=1,{hdr}format=yuv420p,{turn}split=2[{label}f][{label}b]");
        // Behind a picture that does not fill the frame: itself, filling it, blurred and a little darker.
        g.Filters.Add($"[{label}b]scale={Width}:{Height}:force_original_aspect_ratio=increase,crop={Width}:{Height},scale={Width / 4}:{Height / 4}," +
                      $"gblur=sigma=12,scale={Width}:{Height},eq=brightness=-0.08[{label}g]");
        g.Filters.Add($"[{label}f]scale={Width}:{Height}:force_original_aspect_ratio=decrease:force_divisible_by=2[{label}p]");
        // A video that ends sooner than asked stands on its last picture; exactly count pictures either way.
        g.Filters.Add($"[{label}g][{label}p]overlay=(W-w)/2:(H-h)/2,setsar=1,format=yuv420p,tpad=stop_mode=clone:stop_duration=2," +
                      $"trim=end_frame={count},setpts=PTS-STARTPTS[{label}]");
        g.Filters.Add(clip.HasAudio
            ? $"[{video}:a:0]aresample={SampleRate}:async=1:first_pts=0,aformat=sample_fmts=s16:channel_layouts=stereo,apad,atrim=end_sample={samples}[{label}a]"
            : $"[{g.Silence(count)}:a]atrim=end_sample={samples}[{label}a]");
    }

    private static List<string> Command(Graph g, int frames, string outFile) =>
    [
        "-v", "error", "-nostdin", "-y", .. g.Inputs, "-filter_complex", string.Join(';', g.Filters),
        "-map", "[v]", "-map", "[a]", "-frames:v", frames.ToString(CultureInfo.InvariantCulture), .. Encoding264, outFile,
    ];

    /// <summary>
    /// The file of one shot: the half second in which the shot before it fades into this one (the movie's first
    /// shot fades in from black), then this shot up to its own last half second, which the next file fades out of.
    /// </summary>
    internal static List<string> ShotArgs(Clip? prev, Clip cur, string outFile, bool mapHdr)
    {
        var g = new Graph();
        var frames = cur.Frames - FadeFrames;
        Part(g, cur, 0, frames, "c", mapHdr);
        if (prev == null)
        {
            g.Filters.Add($"[c]fade=t=in:st=0:d={N(FadeFrames / (double)Fps)}[v]");
            g.Filters.Add($"[ca]afade=t=in:st=0:d={N(FadeFrames / (double)Fps)}[a]");
        }
        else
        {
            Part(g, prev, prev.Frames - FadeFrames, FadeFrames, "p", mapHdr);
            g.Filters.Add($"[p][c]xfade=transition=fade:duration={N(FadeFrames / (double)Fps)}:offset=0[v]");
            g.Filters.Add($"[pa][ca]acrossfade=ns={FadeSamples}:c1=tri:c2=tri[a]");
        }
        return Command(g, frames, outFile);
    }

    /// <summary>The movie's last half second: the last shot fades out.</summary>
    internal static List<string> EndArgs(Clip last, string outFile, bool mapHdr)
    {
        var g = new Graph();
        Part(g, last, last.Frames - FadeFrames, FadeFrames, "p", mapHdr);
        g.Filters.Add($"[p]fade=t=out:st=0:d={N(FadeFrames / (double)Fps)}[v]");
        g.Filters.Add($"[pa]afade=t=out:st=0:d={N(FadeFrames / (double)Fps)}[a]");
        return Command(g, FadeFrames, outFile);
    }

    /// <summary>
    /// The shots' files joined as they are (no picture is encoded again), their sound mixed with the music: the
    /// pieces one after another for the movie's length, fading in and out, turned down while the videos speak.
    /// </summary>
    /// <summary>How far (seconds) a change of shots moves to get onto a beat.</summary>
    private const double BeatReach = 1.2;

    /// <summary>
    /// The shots made a little longer or shorter so each change (the middle of its fade) falls on a beat of the
    /// music: the first beat of a bar most, the third one next, any beat otherwise, a strong one more than a weak
    /// one, a near one more than a far one. A video is never longer than what it has after its start, a view of a
    /// 360 video never longer than it was made, and no shot shorter than a second.
    /// </summary>
    internal static List<Clip> OnBeats(IReadOnlyList<Clip> clips, IReadOnlyList<Beat> beats)
    {
        var result = clips.ToList();
        if (beats.Count == 0) return result;
        var at = 0;
        for (var i = 0; i < result.Count - 1; i++)
        {
            var clip = result[i];
            var change = (at + clip.Frames - FadeFrames / 2.0) / Fps;
            var least = Math.Max(2 * FadeFrames, clip.Frames - (int)(BeatReach * Fps));
            var most = Math.Min(clip.MaxFrames ?? int.MaxValue, clip.Frames + (int)(BeatReach * Fps));
            var best = -1;
            var bestValue = double.NegativeInfinity;
            foreach (var beat in beats)
            {
                var off = Math.Abs(beat.Seconds - change);
                if (off > BeatReach) continue;
                var frames = (int)Math.Round(beat.Seconds * Fps - at + FadeFrames / 2.0);
                if (frames < least || frames > most) continue;
                var value = (beat.Downbeat ? 1 : beat.HalfBar ? 0.6 : 0.3) * (0.5 + 0.5 * beat.Strength) - 0.4 * off / BeatReach;
                if (value > bestValue)
                {
                    bestValue = value;
                    best = frames;
                }
            }
            if (best > 0) result[i] = clip with { Frames = best };
            at += result[i].Frames - FadeFrames;
        }
        return result;
    }

    /// <summary>When in the movie (seconds, the fades in and out included) a video plays its own sound.</summary>
    internal static List<(double Start, double End)> Voices(IReadOnlyList<Clip> clips)
    {
        var voices = new List<(double, double)>();
        var at = 0;
        foreach (var clip in clips)
        {
            if (!clip.Still && clip.HasAudio) voices.Add((at / (double)Fps, (at + clip.Frames) / (double)Fps));
            at += clip.Frames - FadeFrames;
        }
        return voices;
    }

    /// <summary>
    /// The music's loudness through the movie (an ffmpeg expression of t): full alone, turned down by the balance
    /// while a video plays its sound, over half a second at each end.
    /// </summary>
    internal static string MusicLevel(IReadOnlyList<(double Start, double End)> voices, int balance)
    {
        var under = Memories.MusicBalance.Linear(Memories.MusicBalance.MusicUnderDb(balance));
        if (voices.Count == 0 || under >= 0.999) return "1";
        // Inside the quotes of the filter its commas need no escaping.
        var inside = string.Join("+", voices.Select(v => $"clip(min((t-{N(v.Start)})/0.5,({N(v.End)}-t)/0.5),0,1)"));
        return $"1-{N(1 - under)}*min(1,{inside})";
    }

    internal static List<string> JoinArgs(string listFile, IReadOnlyList<string> music, double seconds, string outFile,
        IReadOnlyList<(double Start, double End)>? voices = null, int balance = Memories.MusicBalance.Default)
    {
        var args = new List<string> { "-v", "error", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", listFile };
        foreach (var piece in music) args.AddRange(["-i", piece]);
        if (music.Count == 0)
            args.AddRange(["-map", "0:v", "-map", "0:a", "-c:v", "copy"]);
        else
        {
            var filters = new List<string> { $"[0:a]aformat=sample_fmts=fltp:sample_rates={SampleRate}:channel_layouts=stereo[own]" };
            for (var i = 0; i < music.Count; i++)
                filters.Add($"[{i + 1}:a:0]aresample={SampleRate},aformat=sample_fmts=fltp:channel_layouts=stereo[m{i}]");
            var pieces = string.Concat(Enumerable.Range(0, music.Count).Select(i => $"[m{i}]"));
            var fadeOut = Math.Min(3, seconds / 4);
            filters.Add($"{pieces}concat=n={music.Count}:v=0:a=1,atrim=duration={N(seconds)},afade=t=in:st=0:d={N(Math.Min(1.5, seconds / 4))}," +
                        $"afade=t=out:st={N(seconds - fadeOut)}:d={N(fadeOut)},volume=-3dB,volume='{MusicLevel(voices ?? [], balance)}':eval=frame[music]");
            // The videos' own sound as the balance says against the music.
            filters.Add($"[own]volume={N(Memories.MusicBalance.VideoDb(balance))}dB[voices]");
            filters.Add("[voices][music]amix=inputs=2:duration=first:normalize=0,alimiter=limit=0.95[a]");
            args.AddRange(["-filter_complex", string.Join(';', filters), "-map", "0:v", "-map", "[a]", "-c:v", "copy"]);
        }
        args.AddRange(["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "-video_track_timescale", "30000", "-f", "mp4", outFile]);
        return args;
    }

    // ---- the music ----

    /// <summary>The pieces of music in a folder (and the folders in it).</summary>
    public static List<string> MusicIn(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => MusicTypes.Contains(Path.GetExtension(f)))
                    .Order(StringComparer.OrdinalIgnoreCase).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Pieces for a movie of this length (and how long each is), in an order the seed decides; a folder with less music plays it again.</summary>
    private static async Task<List<(string File, double Seconds)>> MusicAsync(string folder, double seconds, int seed, CancellationToken ct)
    {
        var all = MusicIn(folder).ToArray();
        new Random(seed).Shuffle(all);
        var lengths = new List<(string File, double Seconds)>();
        var have = 0.0;
        // Only as many as are needed are looked at.
        foreach (var file in all)
        {
            if (have >= seconds) break;
            if (await FFmpeg.StreamInfoAsync(file, ct) is not { HasAudio: true, Seconds: > 5 } info) continue;
            lengths.Add((file, info.Seconds));
            have += info.Seconds;
        }
        var pieces = Pieces(lengths, seconds);
        return pieces.Select(f => lengths.First(l => l.File == f)).ToList();
    }

    /// <summary>The pieces in their order until the length is covered, from the first one again when they are too short together.</summary>
    internal static List<string> Pieces(IReadOnlyList<(string File, double Seconds)> music, double seconds)
    {
        var pieces = new List<string>();
        if (music.Count == 0) return pieces;
        var have = 0.0;
        for (var i = 0; have < seconds && pieces.Count < 60; i++)
        {
            pieces.Add(music[i % music.Count].File);
            have += music[i % music.Count].Seconds;
        }
        return pieces;
    }
}
