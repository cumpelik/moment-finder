using MomentFinder.Media;
using MomentFinder.Memories;

namespace MomentFinder.Tests;

/// <summary>The seam between the two lenses of a 360 video in a view cut from it: no doubled things, no stripe of another light.</summary>
public class Seam360Tests
{
    private const int Size = 960;
    private static readonly LensModel Calibration = LensModel.Default;

    [Fact]
    public void WhatTheLensesShowApartIsBroughtTogether()
    {
        // The back lens shows everything on the seam 1.8 degrees further in than its calibration says (as something
        // near does, seen from two lenses a few centimetres apart).
        var truth = Calibration with { F1 = Calibration.F * 0.98 };
        var scene = Detail(3);
        var input = Picture(truth, (_, x, y, z) => (scene(x, y, z), 128, 128));

        var seam = new Seam360();
        seam.Take(input, Size * 2, Size, Size, Calibration);

        for (var place = 0; place < Seam360.Places; place++) Assert.InRange(seam.ShiftAt(place), -2.05, -1.55);
        // A view of the seam: put together as the lenses are, the two pictures lie over each other out of place and
        // wash each other out; brought together, the seam is as crisp as the rest.
        var apart = Crispness(View(input, null));
        var together = Crispness(View(input, seam));
        Assert.True(apart < 0.8, $"apart {apart:0.00}");
        Assert.True(together > 0.9, $"together {together:0.00}");
    }

    [Fact]
    public void TheLightOfTheLensesMeetsWithoutAStripe()
    {
        // Snow all around. The back lens is tinted along its edge (the sun from the side), the front one is darker.
        var input = Picture(Calibration, (lens, _, _, z) =>
        {
            var inside = Math.Asin(Math.Abs(z)) * 180 / Math.PI;
            return lens == 0 ? (170, 128, 128) : (180, 128, 128 + 3 * Math.Clamp((8 - inside) / 5, 0, 1));
        });
        var seam = new Seam360();
        seam.Take(input, Size * 2, Size, Size, Calibration);

        var raw = View(input, null);
        var matched = View(input, seam);
        var row = Cut360.Height / 2;
        double Luma(byte[] view, int x) => Enumerable.Range(x - 20, 40).Average(i => (double)view[row * Cut360.Width + i]);
        double Tint(byte[] view, int x) => view[Cut360.Width * Cut360.Height * 5 / 4 + row / 2 * (Cut360.Width / 2) + x / 2];
        var columns = Enumerable.Range(1, 18).Select(i => i * 100).ToList();
        // As the lenses are: a step of brightness on the seam and a tinted band beside it.
        Assert.True(Luma(raw, 300) < Luma(raw, 1600) - 8);
        Assert.Contains(columns, x => Tint(raw, x) >= 130.5);
        // Matched: one brightness on both sides (between the two), no tint anywhere.
        Assert.InRange(Luma(matched, 300) - Luma(matched, 1600), -1.5, 1.5);
        Assert.InRange(Luma(matched, 300), 172, 178);
        Assert.All(columns, x => Assert.InRange(Tint(matched, x), 127, 129));
    }

    /// <summary>A view to the side, where the seam runs down its middle (1920 x 1080, YUV 4:2:0).</summary>
    private static byte[] View(byte[] input, Seam360? seam)
    {
        var output = new byte[Cut360.Width * Cut360.Height * 3 / 2];
        var source = new Cut360.Source("", true, Size, Size, false, false, Calibration);
        Cut360.Render(input, Size * 2, Size, source, Rot3.Identity, new Camera(90, 0, 70), null, output, null, seam);
        return output;
    }

    /// <summary>How much detail the strip on the seam has, against the same strips a quarter of the view to each side.</summary>
    private static double Crispness(byte[] view)
    {
        double Detail(int middle)
        {
            double sum = 0;
            var n = 0;
            for (var y = 200; y < Cut360.Height - 200; y++)
                for (var x = middle - 12; x < middle + 12; x++, n++)
                    sum += Math.Abs(view[y * Cut360.Width + x] - view[y * Cut360.Width + x + 6]);
            return sum / n;
        }
        return Detail(Cut360.Width / 2) / ((Detail(Cut360.Width / 4) + Detail(Cut360.Width * 3 / 4)) / 2);
    }

    /// <summary>A scene full of fine detail (waves of one to six degrees), the same in every direction's own way.</summary>
    private static Func<double, double, double, double> Detail(int seed)
    {
        var random = new Random(seed);
        var waves = Enumerable.Range(0, 40).Select(_ =>
        {
            var k = 60 + random.NextDouble() * 240;
            var (x, y, z) = (random.NextDouble() - 0.5, random.NextDouble() - 0.5, random.NextDouble() - 0.5);
            var n = Math.Sqrt(x * x + y * y + z * z);
            return (X: x / n * k, Y: y / n * k, Z: z / n * k, Phase: random.NextDouble() * 2 * Math.PI, Amplitude: 4 + random.NextDouble() * 8);
        }).ToArray();
        return (x, y, z) => 128 + waves.Sum(w => w.Amplitude * Math.Sin(w.X * x + w.Y * y + w.Z * z + w.Phase));
    }

    /// <summary>
    /// Both lenses side by side (YUV 4:2:0) as a camera of this model takes them: for each lens and direction the
    /// brightness and the two colour values.
    /// </summary>
    private static byte[] Picture(LensModel model, Func<int, double, double, double, (double Y, double U, double V)> light)
    {
        var width = Size * 2;
        var input = new byte[width * Size * 3 / 2];
        var half = Size / 2;
        Parallel.For(0, Size, j =>
        {
            for (var i = 0; i < width; i++)
            {
                var lens = i / Size;
                var (x, y, z) = SeamFitTests.FromLens(lens, (i % Size + 0.5) / Size, (j + 0.5) / Size, model);
                input[j * width + i] = (byte)Math.Clamp(Math.Round(light(lens, x, y, z).Y), 0, 255);
                if (i % 2 != 0 || j % 2 != 0) continue;
                (x, y, z) = SeamFitTests.FromLens(lens, (i % Size + 1.0) / Size, (j + 1.0) / Size, model);
                var (_, u, v) = light(lens, x, y, z);
                var o = j / 2 * (width / 2) + i / 2;
                input[width * Size + o] = (byte)Math.Clamp(Math.Round(u), 0, 255);
                input[width * Size + half * (width / 2) + o] = (byte)Math.Clamp(Math.Round(v), 0, 255);
            }
        });
        return input;
    }
}
