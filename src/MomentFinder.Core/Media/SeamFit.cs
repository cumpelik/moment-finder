using System.Collections.Concurrent;
using System.Numerics;

namespace MomentFinder.Media;

/// <summary>
/// Where the two lenses of a 360 camera meet, the camera's own calibration leaves them up to 2 degrees apart
/// (measured on Insta360 X4 footage): a person crossing the seam shows twice there, half transparent. Fitted on the
/// footage: along the seam, small patches of the front lens are found in the back lens (how far off), and the back
/// lens is turned, scaled and moved until they meet. Once for each camera (its calibration), in this run of the app.
/// </summary>
public static class SeamFit
{
    /// <summary>Pictures of a video looked at, spread over it.</summary>
    private const int Frames = 5;
    /// <summary>The size each lens is looked at in (pixels): about 5 to a degree on the seam.</summary>
    private const int Size = 1920;
    /// <summary>A patch: this far along the seam and across it to each side (degrees), sampled this densely.</summary>
    private const double Along = 4, Across = 2.5, Step = 0.15;
    /// <summary>How far off the back lens may be (degrees, along and across the seam).</summary>
    private const double SearchAlong = 3, SearchAcross = 2.5;
    /// <summary>A patch counts when it has this much texture (spread of grey) and is found this surely (correlation).</summary>
    private const double MinTexture = 6, MinMatch = 0.7;
    /// <summary>Fewer patches found than this: nothing fitted (all snow, night, a dark bag).</summary>
    private const int MinPatches = 20;

    private static readonly ConcurrentDictionary<LensModel, LensModel> Fitted = new();
    private static readonly Dictionary<LensModel, Task<LensModel>> Running = new();
    private static readonly ConcurrentDictionary<string, bool> Tried = new();

    /// <summary>The model fitted for this calibration, or the calibration itself when none was fitted yet.</summary>
    public static LensModel Known(LensModel calibration) => Fitted.GetValueOrDefault(calibration, calibration);

    /// <summary>
    /// The lens model of a 360 video with the lenses meeting where they overlap: fitted on its pictures the first
    /// time its camera is seen (a few seconds), as it is afterwards. When nothing could be fitted, the calibration.
    /// </summary>
    public static Task<LensModel> FitAsync(string path, CancellationToken ct) =>
        FitAsync(path, calibration => FitFileAsync(path, calibration, CancellationToken.None), ct);

    /// <summary>
    /// As FitAsync, for a video in the cloud: its calibration from its end read already (tail, Still360.TailAsync),
    /// its pictures as both lenses side by side (lenses: the picture at a share of the video, Still360.LensesAsync).
    /// </summary>
    public static Task<LensModel> FitAsync(string tail, Func<double, CancellationToken, Task<string?>> lenses, CancellationToken ct) =>
        FitAsync(tail, calibration => FitPicturesAsync(lenses, calibration, CancellationToken.None), ct);

    private static async Task<LensModel> FitAsync(string path, Func<LensModel, Task<LensModel>> fit, CancellationToken ct)
    {
        var calibration = Fisheye360.CalibrationOf(path);
        if (Fitted.TryGetValue(calibration, out var known)) return known;
        // Not here yet (in the cloud): fitted once it is downloaded, not given up on now.
        if (!File.Exists(path)) return calibration;
        Task<LensModel> task;
        lock (Running)
        {
            // Being fitted (on this video or another of the camera): its result, so all views of a run are alike.
            if (!Running.TryGetValue(calibration, out task!))
            {
                if (!Tried.TryAdd(path, true)) return calibration;
                Running[calibration] = task = Task.Run(() => fit(calibration));
            }
        }
        var model = await task.WaitAsync(ct);
        if (model != calibration) Fitted[calibration] = model;
        // Nothing fitted on this video: another one of the camera may do (not the same again).
        lock (Running)
            if (Running.TryGetValue(calibration, out var running) && running == task) Running.Remove(calibration);
        return model;
    }

    private static async Task<LensModel> FitFileAsync(string path, LensModel calibration, CancellationToken ct)
    {
        var seconds = (await FFmpeg.ProbeAsync(path, ct))?.DurationMs / 1000.0 ?? 0;
        if (seconds <= 0) return calibration;
        var dir = Path.Combine(Path.GetTempPath(), "momentfinder-seam-" + Guid.NewGuid().ToString("N"));
        try
        {
            var frames = new List<(float[], float[])>();
            for (var i = 0; i < Frames; i++)
            {
                var at = seconds * (i + 0.5) / Frames;
                if (await FFmpeg.ExtractDualFrameAsync(path, at, Path.Combine(dir, i.ToString()), Size, ct) is not { } frame) continue;
                frames.Add((Grey(RgbImage.Load(frame.Lens0, Size)), Grey(RgbImage.Load(frame.Lens1, Size))));
            }
            return Fit(frames, Size, calibration) ?? calibration;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException)
        {
            return calibration;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<LensModel> FitPicturesAsync(Func<double, CancellationToken, Task<string?>> lenses, LensModel calibration,
        CancellationToken ct)
    {
        try
        {
            var frames = new List<(float[], float[])>();
            for (var i = 0; i < Frames; i++)
            {
                if (await lenses((i + 0.5) / Frames, ct) is not { } file) continue;
                var both = RgbImage.Load(file, 2 * Size);
                if (both.Width != 2 * Size || both.Height != Size) continue;
                frames.Add((Grey(both, 0), Grey(both, Size)));
            }
            return Fit(frames, Size, calibration) ?? calibration;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or ImageMagick.MagickException)
        {
            return calibration;
        }
    }

    /// <summary>The square of a picture from that column on (one lens of both side by side), grey.</summary>
    private static float[] Grey(RgbImage image, int fromX)
    {
        var size = image.Height;
        var grey = new float[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var i = (y * image.Width + fromX + x) * 3;
                grey[y * size + x] = (image.Data[i] + image.Data[i + 1] + image.Data[i + 2]) / 3f;
            }
        return grey;
    }

    internal static float[] Grey(RgbImage image)
    {
        var grey = new float[image.Width * image.Height];
        for (var i = 0; i < grey.Length; i++)
            grey[i] = (image.Data[i * 3] + image.Data[i * 3 + 1] + image.Data[i * 3 + 2]) / 3f;
        return grey;
    }

    /// <summary>
    /// The model fitted on pictures of both lenses (grey, size x size each), or null when too little of the seam
    /// could be matched, or the fit does not bring the lenses closer.
    /// </summary>
    internal static LensModel? Fit(IReadOnlyList<(float[] Lens0, float[] Lens1)> frames, int size, LensModel model)
    {
        // The patches: around directions on the seam (z = 0), each 10 degrees, of every picture.
        var patches = new List<Patch>();
        for (var f = 0; f < frames.Count; f++)
            for (var alpha = 0; alpha < 360; alpha += 10)
                if (Patch.Of(frames[f].Lens0, size, alpha, model) is { } patch) patches.Add(patch with { Frame = f });
        if (patches.Count < MinPatches) return null;

        // Where each is in the back lens as it is now (best of shifted patches), the sure ones.
        var found = patches.AsParallel().AsOrdered()
            .Select(p => (Patch: p, Shift: p.BestShift(frames[p.Frame].Lens1, size, model)))
            .Where(p => p.Shift.Match >= MinMatch && Math.Abs(p.Shift.Along) < SearchAlong - 0.1 && Math.Abs(p.Shift.Across) < SearchAcross - 0.1)
            .ToList();
        if (found.Count < MinPatches) return null;

        // The corrections that put each patch's middle where it was found (least squares, Gauss-Newton).
        var targets = found.Select(p => InLens1(p.Patch.Direction(p.Shift.Along, p.Shift.Across), model)).ToArray();
        var middles = found.Select(p => p.Patch.Direction(0, 0)).ToArray();
        double[] Residuals(double[] q)
        {
            var m = With(model, q);
            var r = new double[middles.Length * 2];
            for (var i = 0; i < middles.Length; i++)
            {
                var (u, v) = InLens1(middles[i], m);
                r[i * 2] = (u - targets[i].U) * 1000;
                r[i * 2 + 1] = (v - targets[i].V) * 1000;
            }
            return r;
        }
        var q = new double[Corrections];
        for (var iteration = 0; iteration < 6; iteration++)
        {
            var r = Residuals(q);
            var jacobian = new double[r.Length, Corrections];
            for (var k = 0; k < Corrections; k++)
            {
                var moved = (double[])q.Clone();
                moved[k] += 0.01;
                var r1 = Residuals(moved);
                for (var i = 0; i < r.Length; i++) jacobian[i, k] = (r1[i] - r[i]) / 0.01;
            }
            var step = Solve(jacobian, r);
            for (var k = 0; k < Corrections; k++) q[k] -= step[k];
        }
        var fitted = With(model, q);
        // Only when the patches now meet better as they are (unshifted), and the corrections are of a lens, not wild.
        var before = found.Average(p => p.Patch.Match(frames[p.Patch.Frame].Lens1, size, model, 0, 0));
        var after = found.Average(p => p.Patch.Match(frames[p.Patch.Frame].Lens1, size, fitted, 0, 0));
        if (after < before + 0.05 || Math.Abs(q[0]) > 5 || Math.Abs(q[1]) > 5 || Math.Abs(q[2]) > 5 || Math.Abs(q[3]) > 50) return null;
        return fitted;
    }

    /// <summary>The corrections of the back lens: tilt x, tilt y, roll (degrees), focal (thousandths), center u, v (thousandths of the frame).</summary>
    private const int Corrections = 6;

    private static LensModel With(LensModel m, double[] q) => m with
    {
        TiltX1 = m.TiltX1 + q[0],
        TiltY1 = m.TiltY1 + q[1],
        Roll1 = m.Roll1 + q[2],
        F1 = m.FocalOf(1) * (1 + q[3] / 1000),
        Cx1 = m.Cx1 + q[4] / 1000,
        Cy1 = m.Cy1 + q[5] / 1000,
    };

    private static (double U, double V) InLens1(Vector3 d, LensModel m) => Fisheye360.InLens(1, d.X, d.Y, d.Z, m);

    /// <summary>The step of Gauss-Newton: (JᵀJ + a little)⁻¹ Jᵀ r.</summary>
    private static double[] Solve(double[,] j, double[] r)
    {
        var n = j.GetLength(1);
        var a = new double[n, n + 1];
        for (var i = 0; i < r.Length; i++)
            for (var x = 0; x < n; x++)
            {
                a[x, n] += j[i, x] * r[i];
                for (var y = 0; y < n; y++) a[x, y] += j[i, x] * j[i, y];
            }
        for (var x = 0; x < n; x++) a[x, x] += 1e-3;
        for (var c = 0; c < n; c++)
        {
            var pivot = c;
            for (var row = c + 1; row < n; row++)
                if (Math.Abs(a[row, c]) > Math.Abs(a[pivot, c])) pivot = row;
            for (var k = 0; k <= n; k++) (a[c, k], a[pivot, k]) = (a[pivot, k], a[c, k]);
            for (var row = 0; row < n; row++)
            {
                if (row == c) continue;
                var factor = a[row, c] / a[c, c];
                for (var k = 0; k <= n; k++) a[row, k] -= factor * a[c, k];
            }
        }
        var x2 = new double[n];
        for (var x = 0; x < n; x++) x2[x] = a[x, n] / a[x, x];
        return x2;
    }

    /// <summary>A small piece of the seam as the front lens sees it.</summary>
    private sealed record Patch(int Frame, int Alpha, float[] Values, double Mean, double Spread)
    {
        private const double Degree = Math.PI / 180;
        private static readonly (double A, double B)[] Grid = MakeGrid();

        private static (double, double)[] MakeGrid()
        {
            var grid = new List<(double, double)>();
            for (var a = -Along; a <= Along + 1e-9; a += Step)
                for (var b = -Across; b <= Across + 1e-9; b += Step)
                    grid.Add((a, b));
            return grid.ToArray();
        }

        /// <summary>The direction a degrees along the seam and b across it from the patch's middle.</summary>
        public Vector3 Direction(double a, double b)
        {
            var alpha = Alpha * Degree;
            var middle = new Vector3((float)Math.Cos(alpha), (float)Math.Sin(alpha), 0);
            var along = new Vector3((float)-Math.Sin(alpha), (float)Math.Cos(alpha), 0);
            return Vector3.Normalize(middle + (float)(a * Degree) * along + (float)(b * Degree) * Vector3.UnitZ);
        }

        public static Patch? Of(float[] lens0, int size, int alpha, LensModel model)
        {
            var patch = new Patch(0, alpha, [], 0, 0);
            var values = new float[Grid.Length];
            for (var i = 0; i < Grid.Length; i++)
            {
                var d = patch.Direction(Grid[i].A, Grid[i].B);
                var (u, v) = Fisheye360.InLens(0, d.X, d.Y, d.Z, model);
                if (Sample(lens0, size, u, v) is not { } value) return null;
                values[i] = value;
            }
            var (mean, spread) = MeanAndSpread(values);
            return spread < MinTexture ? null : patch with { Values = values, Mean = mean, Spread = spread };
        }

        /// <summary>How alike the back lens is to the patch (correlation) when shifted by a, b degrees.</summary>
        public double Match(float[] lens1, int size, LensModel model, double a, double b)
        {
            var other = new float[Grid.Length];
            for (var i = 0; i < Grid.Length; i++)
            {
                var d = Direction(Grid[i].A + a, Grid[i].B + b);
                var (u, v) = Fisheye360.InLens(1, d.X, d.Y, d.Z, model);
                if (Sample(lens1, size, u, v) is not { } value) return -1;
                other[i] = value;
            }
            var (mean, spread) = MeanAndSpread(other);
            if (spread < 1) return -1;
            double sum = 0;
            for (var i = 0; i < other.Length; i++) sum += (Values[i] - Mean) * (other[i] - mean);
            return sum / other.Length / (Spread * spread);
        }

        /// <summary>The shift (degrees along and across) at which the back lens matches best: coarse, then fine.</summary>
        public (double Along, double Across, double Match) BestShift(float[] lens1, int size, LensModel model)
        {
            var best = (Along: 0.0, Across: 0.0, Match: Match(lens1, size, model, 0, 0));
            for (var a = -SearchAlong; a <= SearchAlong + 1e-9; a += 0.25)
                for (var b = -SearchAcross; b <= SearchAcross + 1e-9; b += 0.25)
                {
                    var m = Match(lens1, size, model, a, b);
                    if (m > best.Match) best = (a, b, m);
                }
            var (ca, cb) = (best.Along, best.Across);
            for (var a = ca - 0.25; a <= ca + 0.25 + 1e-9; a += 0.05)
                for (var b = cb - 0.25; b <= cb + 0.25 + 1e-9; b += 0.05)
                {
                    var m = Match(lens1, size, model, a, b);
                    if (m > best.Match) best = (a, b, m);
                }
            return best;
        }

        private static (double Mean, double Spread) MeanAndSpread(float[] values)
        {
            double mean = 0;
            foreach (var v in values) mean += v;
            mean /= values.Length;
            double sum = 0;
            foreach (var v in values) sum += (v - mean) * (v - mean);
            return (mean, Math.Sqrt(sum / values.Length));
        }

        private static float? Sample(float[] image, int size, double u, double v)
        {
            var x = (float)(u * size - 0.5);
            var y = (float)(v * size - 0.5);
            var x0 = (int)MathF.Floor(x);
            var y0 = (int)MathF.Floor(y);
            if (x0 < 0 || y0 < 0 || x0 + 1 >= size || y0 + 1 >= size) return null;
            float fx = x - x0, fy = y - y0;
            var o = y0 * size + x0;
            return (image[o] * (1 - fx) + image[o + 1] * fx) * (1 - fy) + (image[o + size] * (1 - fx) + image[o + size + 1] * fx) * fy;
        }
    }
}
