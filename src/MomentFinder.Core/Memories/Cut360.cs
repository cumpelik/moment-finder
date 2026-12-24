using System.Globalization;
using System.Threading.Channels;
using MomentFinder.Media;

namespace MomentFinder.Memories;

/// <summary>
/// A part of a 360 video as an ordinary video: a view turned and zoomed after the people (Follow360), picture by
/// picture, 1920 x 1080 at 30 pictures a second, with the sound of the original. Read from the original's two lenses
/// at their full size (sharp also when zoomed in, leveled by the camera's own motion sensors), or from the leveled
/// playing copy when the original is not on this computer.
///
/// One ffmpeg decodes, the pictures come here as raw YUV, each output picture is sampled from them, and a second
/// ffmpeg encodes them (as the playing copies are made, FFmpeg.Make360ProxyAsync).
/// </summary>
public static class Cut360
{
    public const int Width = 1920, Height = 1080, Fps = 30;
    /// <summary>The output pixel positions are worked out exactly on this grid and in between linearly (fast, and far below a pixel off).</summary>
    private const int Cell = 8;

    /// <summary>What a cut is read from.</summary>
    /// <param name="Lenses">The original: both fisheye lenses (otherwise the leveled equirectangular playing copy).</param>
    /// <param name="FrameWidth">Of one lens, or of the whole copy.</param>
    /// <param name="FullRange">Its YUV uses the whole 0..255 (Insta360's originals): brought to the usual video range.</param>
    public sealed record Source(string Path, bool Lenses, int FrameWidth, int FrameHeight, bool FullRange, bool HasAudio,
        LensModel? Model = null, Insta360Motion? Motion = null);

    /// <summary>
    /// The original (path of an .insv on this computer) as a source, its lenses meeting on the seam (SeamFit); null
    /// when it cannot be read.
    /// </summary>
    public static async Task<Source?> OriginalAsync(string path, CancellationToken ct)
    {
        if (await FFmpeg.ProbeStreamsAsync(path, ct) is not { Width: > 0 } info) return null;
        return new Source(path, true, info.Width, info.Height, info.FullRange, info.HasAudio, await SeamFit.FitAsync(path, ct), Fisheye360.MotionOf(path));
    }

    /// <summary>
    /// The original in the cloud, read from its address as it is cut (only that part comes, not the gigabytes of the
    /// whole video). tail: its end saved (Still360.TailAsync, the camera's motion), model: its lenses (SeamFit).
    /// </summary>
    public static async Task<Source?> CloudAsync(string url, string tail, LensModel model, CancellationToken ct)
    {
        if (await FFmpeg.ProbeStreamsAsync(url, ct) is not { Width: > 0 } info) return null;
        return new Source(url, true, info.Width, info.Height, info.FullRange, info.HasAudio, model, Fisheye360.MotionOf(tail));
    }

    /// <summary>The playing copy (leveled already) as a source.</summary>
    public static async Task<Source?> CopyAsync(string path, CancellationToken ct)
    {
        if (await FFmpeg.ProbeStreamsAsync(path, ct) is not { Width: > 0 } info) return null;
        return new Source(path, false, info.Width, info.Height, info.FullRange, info.HasAudio);
    }

    /// <summary>
    /// Renders the cut from startSeconds on, one picture for each camera. False when ffmpeg failed (errors says why);
    /// cancelled, nothing is left behind.
    /// </summary>
    public static async Task<(bool Ok, string Errors)> RenderAsync(Source source, double startSeconds, IReadOnlyList<Camera> cameras, string outFile,
        IProgress<double>? progress, CancellationToken ct)
    {
        var seconds = cameras.Count / (double)Fps;
        // A view that stays in one lens the whole time needs only that lens: half the decoding.
        var only = source.Lenses ? OneLens(source, startSeconds, cameras) : null;
        var (inWidth, inHeight) = source.Lenses && only == null ? (source.FrameWidth * 2, source.FrameHeight) : (source.FrameWidth, source.FrameHeight);
        var start = startSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var length = (seconds + 1).ToString("0.###", CultureInfo.InvariantCulture);
        var picture = !source.Lenses ? "[0:v:0]" : only is { } one ? $"[0:v:{one}]" : "[0:v:0][0:v:1]hstack,";
        var tmp = outFile + ".part.mp4";
        // The pictures come at the video's own rate (of a faster video the first one around each output picture's
        // time), each with its time (showinfo): the leveling must be that of the moment the picture was taken. Leveled
        // at the output picture's time instead (up to half a picture off at 25 a second), every shake of the stick
        // comes back.
        var bin = $"floor(t*{Fps}+0.5)";
        using var decode = FFmpeg.StartFfmpeg([
            "-hide_banner", "-nostats", "-v", "info", "-nostdin", "-hwaccel", "auto", "-ss", start, "-t", length, "-i", source.Path,
            "-filter_complex", $"{picture}select='isnan(prev_selected_t)+gt({bin}\\,floor(prev_selected_t*{Fps}+0.5))',showinfo=checksum=0," +
                               "format=pix_fmts=yuv420p|yuvj420p[v]",
            // Each picture once, as it comes: otherwise the raw output keeps a steady rate and adds a copy of the
            // first picture when it starts a little after 0 (a cut starting between two pictures), and every picture
            // after it would be leveled with the motion of the one before.
            "-map", "[v]", "-fps_mode", "passthrough", "-f", "rawvideo", "-",
        ]);
        using var encode = FFmpeg.StartFfmpeg([
            "-v", "error", "-nostdin", "-y", "-f", "rawvideo", "-pix_fmt", "yuv420p", "-s", $"{Width}x{Height}", "-r", Fps.ToString(CultureInfo.InvariantCulture),
            "-i", "-", .. source.HasAudio ? new[] { "-ss", start, "-t", length, "-i", source.Path, "-map", "0:v", "-map", "1:a:0" } : ["-map", "0:v"],
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p",
            "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
            "-x264-params", "colorprim=bt709:transfer=bt709:colormatrix=bt709",
            "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-movflags", "+faststart", tmp,
        ]);
        // The times of the pictures, from showinfo's lines; the rest of what the decoder says is kept for errors.
        var times = Channel.CreateUnbounded<double>();
        var decodeErrors = Task.Run(async () =>
        {
            var said = new Queue<string>();
            try
            {
                while (await decode.StandardError.ReadLineAsync(CancellationToken.None) is { } line)
                {
                    if (PictureTime(line) is { } t) times.Writer.TryWrite(t);
                    else if (!line.StartsWith("[Parsed_showinfo", StringComparison.Ordinal) && !line.StartsWith(' '))
                    {
                        said.Enqueue(line);
                        if (said.Count > 20) said.Dequeue();
                    }
                }
            }
            finally
            {
                times.Writer.TryComplete();
            }
            return string.Join('\n', said);
        });
        var encodeErrors = encode.StandardError.ReadToEndAsync(CancellationToken.None);
        var inBytes = inWidth * inHeight * 3 / 2;
        // Pictures on their way: the one shown, the next one (to know when it takes over), one read meanwhile.
        var free = Channel.CreateBounded<byte[]>(4);
        var full = Channel.CreateBounded<(byte[] Picture, double Time)>(2);
        for (var i = 0; i < 4; i++) free.Writer.TryWrite(new byte[inBytes]);
        var range = Range(source.FullRange);
        var output = new byte[Width * Height * 3 / 2];
        try
        {
            var reading = Task.Run(async () =>
            {
                try
                {
                    var stream = decode.StandardOutput.BaseStream;
                    var last = double.NaN;
                    while (true)
                    {
                        var buffer = await free.Reader.ReadAsync(ct);
                        var read = 0;
                        while (read < inBytes)
                        {
                            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
                            if (n == 0) break;
                            read += n;
                        }
                        if (read < inBytes) break;
                        // Without its time (should not happen): right after the one before.
                        var time = await times.Reader.WaitToReadAsync(ct) && times.Reader.TryRead(out var t) ? t
                            : double.IsNaN(last) ? 0 : last + 1.0 / Fps;
                        last = time;
                        await full.Writer.WriteAsync((buffer, time), ct);
                    }
                }
                finally
                {
                    full.Writer.TryComplete();
                }
            }, ct);
            var sink = encode.StandardInput.BaseStream;
            async Task<(byte[] Picture, double Time)?> NextAsync() =>
                await full.Reader.WaitToReadAsync(ct) && full.Reader.TryRead(out var p) ? p : null;
            var shown = await NextAsync();
            var next = await NextAsync();
            // Where the two lenses meet and how their light differs there, followed from picture to picture.
            Seam360? seam = null;
            for (var frame = 0; frame < cameras.Count && shown != null; frame++)
            {
                // The picture taken nearest to this output picture's time (a slower video: some are shown twice).
                var at = frame / (double)Fps;
                while (next is { } n && n.Time <= at + 0.5 / Fps)
                {
                    await free.Writer.WriteAsync(shown.Value.Picture, ct);
                    shown = next;
                    next = await NextAsync();
                }
                var (input, time) = shown.Value;
                var level = source.Lenses ? source.Motion?.LensFromLevel(startSeconds + time) ?? Rot3.Identity : Rot3.Identity;
                if (source.Lenses && only == null) (seam ??= new Seam360()).Take(input, inWidth, inHeight, source.FrameWidth, source.Model);
                Render(input, inWidth, inHeight, source, level, cameras[frame], range, output, only, seam);
                await sink.WriteAsync(output, ct);
                progress?.Report((frame + 1) / (double)cameras.Count);
            }
            // The decoder may still be writing (the cut is shorter than what it reads): the reader must not wait on a full channel.
            full.Writer.TryComplete();
            while (full.Reader.TryRead(out _)) { }
            free.Writer.TryComplete();
            try { if (!decode.HasExited) decode.Kill(true); } catch (InvalidOperationException) { }
            try { await reading; } catch (Exception e) when (e is ChannelClosedException or IOException) { }
            // The video ended before the cut: what there is.
            encode.StandardInput.Close();
            await encode.WaitForExitAsync(ct);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ChannelClosedException)
        {
            foreach (var p in new[] { decode, encode })
                try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { }
            try { await encode.WaitForExitAsync(CancellationToken.None); File.Delete(tmp); } catch (IOException) { }
            if (e is OperationCanceledException) throw;
            return (false, (await decodeErrors) + (await encodeErrors) + e.Message);
        }
        var errors = (await decodeErrors) + (await encodeErrors);
        if (encode.ExitCode != 0 || !File.Exists(tmp))
        {
            try { File.Delete(tmp); } catch (IOException) { }
            return (false, errors);
        }
        File.Move(tmp, outFile, true);
        return (true, errors);
    }

    /// <summary>The time of a picture from showinfo's line about it ("... n: 12 pts: 480 pts_time:0.48 ..."), or null for other lines.</summary>
    internal static double? PictureTime(string line)
    {
        if (!line.StartsWith("[Parsed_showinfo", StringComparison.Ordinal)) return null;
        var at = line.IndexOf(" pts_time:", StringComparison.Ordinal);
        if (at < 0) return null;
        var value = line.AsSpan(at + 10).TrimStart();
        var end = value.IndexOf(' ');
        if (end >= 0) value = value[..end];
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : null;
    }

    /// <summary>
    /// The lens a view sees through the whole cut, when it never comes near the other one (its edges and middle
    /// looked at every few pictures); null: it needs both.
    /// </summary>
    internal static int? OneLens(Source source, double startSeconds, IReadOnlyList<Camera> cameras)
    {
        const double clear = 0.06;
        double low = 1, high = -1;
        for (var k = 0; k < cameras.Count; k += 3)
        {
            var c = cameras[k];
            var level = source.Motion?.LensFromLevel(startSeconds + k / (double)Fps) ?? Rot3.Identity;
            foreach (var (px, py) in new[] { (0, 0), (Width / 2, 0), (Width, 0), (0, Height / 2), (Width / 2, Height / 2), (Width, Height / 2), (0, Height), (Width / 2, Height), (Width, Height) })
            {
                var (rx, ry, rz) = Fisheye360.ViewRay(c.Yaw, c.Pitch, c.Fov, Width, Height, px, py);
                var (_, _, z) = level.Apply(rx, ry, rz);
                low = Math.Min(low, z);
                high = Math.Max(high, z);
            }
        }
        return low > clear ? 0 : high < -clear ? 1 : null;
    }

    /// <summary>Full range values to video range (a table for luma, one for the colour planes); null: kept as they are.</summary>
    private static (byte[] Luma, byte[] Chroma)? Range(bool full)
    {
        if (!full) return null;
        var luma = new byte[256];
        var chroma = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            luma[i] = (byte)Math.Round(16 + i * 219 / 255.0);
            chroma[i] = (byte)Math.Round(128 + (i - 128) * 224 / 255.0);
        }
        return (luma, chroma);
    }

    /// <summary>
    /// One output picture (YUV 4:2:0) from one input picture: for each pixel the direction it looks in, where that is
    /// in the lenses (or on the map of the copy), and the colour there (bilinear). Where the lenses overlap both are
    /// mixed over a narrow band (Fisheye360.FrontWeight), as the playing copies are made.
    /// </summary>
    /// <param name="only">Only this lens was decoded (the input is that lens alone).</param>
    /// <param name="seam">Where the lenses meet and how their light differs (Seam360): brought together. Null: taken as they are.</param>
    internal static void Render(byte[] input, int inWidth, int inHeight, Source source, Rot3 level, Camera camera, (byte[] Luma, byte[] Chroma)? range,
        byte[] output, int? only = null, Seam360? seam = null)
    {
        // For each grid point: x, y in lens 0 (or the map), x, y in lens 1, the share of lens 0 (in input pixels),
        // and what brings the lenses' light together: brightness (lens 0, lens 1 the opposite), then what is
        // added to the two colour planes of lens 0 and of lens 1.
        int gw = Width / Cell + 2, gh = Height / Cell + 2;
        var grid = new float[gw * gh * Values];
        var lens = source.FrameWidth;
        Parallel.For(0, gh, gj =>
        {
            for (var gi = 0; gi < gw; gi++)
            {
                var (x, y, z) = Fisheye360.ViewRay(camera.Yaw, camera.Pitch, camera.Fov, Width, Height, gi * Cell, gj * Cell);
                var o = (gj * gw + gi) * Values;
                if (only is { } one)
                {
                    (x, y, z) = level.Apply(x, y, z);
                    var (u, v) = Fisheye360.InLens(one, x, y, z, source.Model);
                    grid[o] = (float)(u * lens);
                    grid[o + 1] = (float)(v * inHeight);
                    grid[o + 4] = 1;
                }
                else if (source.Lenses)
                {
                    (x, y, z) = level.Apply(x, y, z);
                    var (x0, y0, z0) = (x, y, z);
                    var (x1, y1, z1) = (x, y, z);
                    if (seam?.At(x, y, z) is { } s)
                    {
                        (grid[o + 5], grid[o + 6], grid[o + 7], grid[o + 8], grid[o + 9]) = (s.Luma, s.U0, s.V0, s.U1, s.V1);
                        if (s.Half != 0)
                        {
                            // Each lens looks a little across the seam, so both show the same thing on it.
                            var beta = Math.Asin(Math.Clamp(z, -1, 1));
                            var flat = Math.Cos(beta);
                            var (flat0, flat1) = (Math.Cos(beta - s.Half) / flat, Math.Cos(beta + s.Half) / flat);
                            (x0, y0, z0) = (x * flat0, y * flat0, Math.Sin(beta - s.Half));
                            (x1, y1, z1) = (x * flat1, y * flat1, Math.Sin(beta + s.Half));
                        }
                    }
                    var (u0, v0) = Fisheye360.InLens(0, x0, y0, z0, source.Model);
                    var (u1, v1) = Fisheye360.InLens(1, x1, y1, z1, source.Model);
                    grid[o] = (float)(u0 * lens);
                    grid[o + 1] = (float)(v0 * inHeight);
                    grid[o + 2] = (float)(lens + u1 * lens);
                    grid[o + 3] = (float)(v1 * inHeight);
                    grid[o + 4] = (float)Fisheye360.FrontWeight(z);
                }
                else
                {
                    var (u, v) = Fisheye360.ToEquirect(x, y, z);
                    grid[o] = (float)(u * inWidth);
                    grid[o + 1] = (float)(v * inHeight);
                    grid[o + 4] = 1;
                }
            }
        });
        // On the map of the copy the grid must not run across its left and right edge (u from 0.99 to 0.01).
        if (!source.Lenses)
            for (var gj = 0; gj < gh; gj++)
                for (var gi = 1; gi < gw; gi++)
                {
                    var o = (gj * gw + gi) * Values;
                    var before = grid[o - Values];
                    while (grid[o] - before > inWidth / 2f) grid[o] -= inWidth;
                    while (before - grid[o] > inWidth / 2f) grid[o] += inWidth;
                }

        var chromaIn = inWidth * inHeight;
        var chromaSize = inWidth / 2 * (inHeight / 2);
        var outChroma = Width * Height;
        var outChromaSize = Width / 2 * (Height / 2);
        Parallel.For(0, Height, j =>
        {
            var chromaRow = j % 2 == 0;
            for (var i = 0; i < Width; i++)
            {
                var (ax, ay, bx, by, w) = At(grid, gw, i + 0.5f, j + 0.5f, out var light);
                var brighter = light.Of(5);
                var luma = Mix(input, 0, inWidth, inHeight, source.Lenses, lens, ax, ay, bx, by, w, 1 + brighter, 1 - brighter, 0, 0);
                output[j * Width + i] = range is { } r ? r.Luma[luma] : luma;
                if (!chromaRow || i % 2 != 0) continue;
                // The colour of a 2 x 2 block: at its middle, on the half size planes.
                var (cx0, cy0, cx1, cy1, cw) = At(grid, gw, i + 1, j + 1, out var colour);
                var o = j / 2 * (Width / 2) + i / 2;
                var u = Mix(input, chromaIn, inWidth / 2, inHeight / 2, source.Lenses, lens / 2, cx0 / 2, cy0 / 2, cx1 / 2, cy1 / 2, cw,
                    1, 1, colour.Of(6), colour.Of(8));
                var v = Mix(input, chromaIn + chromaSize, inWidth / 2, inHeight / 2, source.Lenses, lens / 2, cx0 / 2, cy0 / 2, cx1 / 2, cy1 / 2, cw,
                    1, 1, colour.Of(7), colour.Of(9));
                output[outChroma + o] = range is { } r1 ? r1.Chroma[u] : u;
                output[outChroma + outChromaSize + o] = range is { } r2 ? r2.Chroma[v] : v;
            }
        });
    }

    /// <summary>What the grid holds for each of its points.</summary>
    private const int Values = 10;

    /// <summary>A place of the output between the grid's four nearest points: any of their values there.</summary>
    private readonly struct Between(float[] grid, int a, int b, float fx, float fy)
    {
        public float Of(int c) => (grid[a + c] * (1 - fx) + grid[a + Values + c] * fx) * (1 - fy) + (grid[b + c] * (1 - fx) + grid[b + Values + c] * fx) * fy;
    }

    /// <summary>
    /// The grid's values at a pixel of the output, between its four nearest points: the places in the lenses and
    /// the share of lens 0; the matching of light is read from what comes back with them.
    /// </summary>
    private static (float, float, float, float, float) At(float[] grid, int gw, float px, float py, out Between between)
    {
        var gx = px / Cell;
        var gy = py / Cell;
        int gi = (int)gx, gj = (int)gy;
        var a = (gj * gw + gi) * Values;
        between = new Between(grid, a, a + gw * Values, gx - gi, gy - gj);
        return (between.Of(0), between.Of(1), between.Of(2), between.Of(3), between.Of(4));
    }

    /// <summary>
    /// One plane's value at a place in lens 0 and in lens 1, mixed by the share of lens 0 (or on the map, wrapping
    /// around). The lenses' light brought together: each lens's value times its gain, plus what is added to it.
    /// </summary>
    private static byte Mix(byte[] input, int plane, int width, int height, bool lenses, int lens, float ax, float ay, float bx, float by, float w,
        float gain0, float gain1, float more0, float more1)
    {
        if (!lenses) return (byte)(Sample(input, plane, width, height, ax, ay, 0, width, true) + 0.5f);
        var a = w > 0 ? Sample(input, plane, width, height, ax, ay, 0, lens, false) * gain0 + more0 : 0;
        var b = w < 1 ? Sample(input, plane, width, height, bx, by, lens, lens, false) * gain1 + more1 : 0;
        return (byte)Math.Clamp(a * w + b * (1 - w) + 0.5f, 0, 255);
    }

    /// <summary>Bilinear, within the columns from left on (one lens: never the other lens's pixels).</summary>
    private static float Sample(byte[] input, int plane, int width, int height, float x, float y, int left, int columns, bool wrap)
    {
        x -= 0.5f;
        y = Math.Clamp(y - 0.5f, 0, height - 1.001f);
        if (wrap)
        {
            x %= width;
            if (x < 0) x += width;
        }
        else x = Math.Clamp(x, left, left + columns - 1.001f);
        var x0 = (int)x;
        var y0 = (int)y;
        float fx = x - x0, fy = y - y0;
        var x1 = wrap ? (x0 + 1) % width : x0 + 1;
        var row0 = plane + y0 * width;
        var row1 = row0 + width;
        return (input[row0 + x0] * (1 - fx) + input[row0 + x1] * fx) * (1 - fy) + (input[row1 + x0] * (1 - fx) + input[row1 + x1] * fx) * fy;
    }
}
