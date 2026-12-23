using MomentFinder.Media;

namespace MomentFinder.Tests;

/// <summary>The two lenses of a 360 camera brought together where they meet, fitted on the pictures.</summary>
public class SeamFitTests
{
    private const int Size = 960;

    [Fact]
    public void TheBackLensIsFittedToTheFrontOneOnTheSeam()
    {
        // The camera as it really is: the back lens tilted, a little wider and turned; its calibration says otherwise.
        var calibration = LensModel.Default;
        var truth = calibration with { TiltX1 = -1.8, TiltY1 = 0.7, Roll1 = 0.4, F1 = calibration.F * 0.988 };
        var frames = new[] { 1, 2 }.Select(seed => Pictures(truth, seed)).ToList();

        var fitted = SeamFit.Fit(frames, Size, calibration);

        Assert.NotNull(fitted);
        // Along the seam the back lens now shows each direction where it really is: within a tenth of a degree
        // (it was off by about two).
        var degree = calibration.F * Math.PI / 180;
        double Off(LensModel model) => Enumerable.Range(0, 36).Select(i => i * 10 * Math.PI / 180).Average(a =>
        {
            var (u, v) = Fisheye360.InLens(1, Math.Cos(a), Math.Sin(a), 0, model);
            var (tu, tv) = Fisheye360.InLens(1, Math.Cos(a), Math.Sin(a), 0, truth);
            return Math.Sqrt((u - tu) * (u - tu) + (v - tv) * (v - tv)) / degree;
        });
        Assert.True(Off(calibration) > 1);
        Assert.True(Off(fitted) < 0.1, $"{Off(fitted):0.00} degrees off");
    }

    [Fact]
    public void PicturesWithoutAnythingOnTheSeamFitNothing()
    {
        var blank = new float[Size * Size];
        Array.Fill(blank, 200f);
        Assert.Null(SeamFit.Fit([(blank, blank)], Size, LensModel.Default));
    }

    /// <summary>Both lenses (grey) of a scene full of detail, as a camera of this model takes it.</summary>
    private static (float[] Lens0, float[] Lens1) Pictures(LensModel model, int seed)
    {
        var random = new Random(seed);
        var waves = Enumerable.Range(0, 40).Select(_ =>
        {
            var k = 10 + random.NextDouble() * 50;
            var (x, y, z) = (random.NextDouble() - 0.5, random.NextDouble() - 0.5, random.NextDouble() - 0.5);
            var n = Math.Sqrt(x * x + y * y + z * z);
            return (X: x / n * k, Y: y / n * k, Z: z / n * k, Phase: random.NextDouble() * 2 * Math.PI, Amplitude: 4 + random.NextDouble() * 8);
        }).ToArray();
        float Scene(double x, double y, double z) =>
            (float)(128 + waves.Sum(w => w.Amplitude * Math.Sin(w.X * x + w.Y * y + w.Z * z + w.Phase)));
        float[] Lens(int lens)
        {
            var image = new float[Size * Size];
            Parallel.For(0, Size, j =>
            {
                for (var i = 0; i < Size; i++)
                {
                    var (x, y, z) = FromLens(lens, (i + 0.5) / Size, (j + 0.5) / Size, model);
                    image[j * Size + i] = Scene(x, y, z);
                }
            });
            return image;
        }
        return (Lens(0), Lens(1));
    }

    /// <summary>The direction a point of a lens picture looks in (Fisheye360.InLens the other way).</summary>
    internal static (double X, double Y, double Z) FromLens(int lens, double u, double v, LensModel m)
    {
        var (cx, cy) = lens == 0 ? (m.Cx0, m.Cy0) : (m.Cx1, m.Cy1);
        double dx = u - cx, dy = cy - v;
        var theta = Math.Sqrt(dx * dx + dy * dy) / m.FocalOf(lens);
        var phi = Math.Atan2(dy, dx);
        double x = Math.Sin(theta) * Math.Cos(phi), y = Math.Sin(theta) * Math.Sin(phi), z = Math.Cos(theta);
        if (lens == 0) return (x, y, z);
        var roll = -m.Roll1 * Math.PI / 180;
        (x, y) = (x * Math.Cos(roll) - y * Math.Sin(roll), x * Math.Sin(roll) + y * Math.Cos(roll));
        (x, z) = (-x, -z);
        var (tx, ty) = (-m.TiltX1 * Math.PI / 180, -m.TiltY1 * Math.PI / 180);
        (x, z) = (x * Math.Cos(ty) + z * Math.Sin(ty), -x * Math.Sin(ty) + z * Math.Cos(ty));
        (y, z) = (y * Math.Cos(tx) - z * Math.Sin(tx), y * Math.Sin(tx) + z * Math.Cos(tx));
        return (x, y, z);
    }
}
