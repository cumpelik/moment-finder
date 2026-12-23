using MomentFinder.Media;

namespace MomentFinder.Memories;

/// <summary>
/// The seam between the two lenses of a 360 video, followed picture by picture through a cut. Two things show the
/// seam as a stripe that wanders through the view when the camera turns in the hand:
///
/// The lenses stand a few centimetres apart, so they see what is near from two places: fitted to each other for
/// one distance (SeamFit), something nearer on the seam loses its middle, something farther shows twice (a letter
/// of a snowboard's name). So all around the seam, a strip of one lens is looked for in the other one, and each
/// lens is moved across the seam by half of what they are apart there, less and less away from it.
///
/// And each lens has its own light. The sun shining at a lens from the side tints its edge (a pink band on the
/// snow, a few degrees wide, right beside the seam): towards its edge each lens is compared with itself a little
/// further in, ring by ring, and what the rings differ by all along a piece of the edge is taken away. What then
/// still differs between the lenses all around goes to the middle of the two for the whole lens; what differs
/// at one place of the seam goes to the middle there and fades out away from it.
/// </summary>
internal sealed class Seam360
{
    /// <summary>The places around the seam where the lenses are compared (every 5 degrees).</summary>
    internal const int Places = 72;
    private const double Degree = Math.PI / 180;

    /// <summary>A strip: this far along the seam to each side and across it (degrees), sampled this densely.</summary>
    private const double Along = 3.75, AlongStep = 0.25, Across = 1.5, Step = 0.125;
    /// <summary>How far from where the lenses met in the picture before the other lens's strip is looked for (degrees).</summary>
    private const double Search = 1;
    /// <summary>
    /// In the first picture nothing is known yet: a narrower strip is looked for further away first (a lens sees
    /// only about five degrees beyond the seam).
    /// </summary>
    private const double FirstAcross = 1, FirstSearch = 3;
    private const int FirstWideRounds = 3;
    /// <summary>A strip tells where the lenses meet when it has this much to see (spread of grey) and is found this surely.</summary>
    private const double MinTexture = 2.5, MinMatch = 0.55;
    /// <summary>And this much less alike this far (degrees) to the side of where it is found.</summary>
    private const double Sharp = 0.5, MinSharp = 0.1;
    /// <summary>The most the lenses are taken apart (degrees): nearer than about half a metre nothing brings them together.</summary>
    private const float MaxShift = 4.5f;
    /// <summary>The part of what was measured that is followed with each picture; with the first picture, in several rounds.</summary>
    private const float Follow = 0.35f, FirstFollow = 0.8f;
    private const int FirstRounds = 10;
    /// <summary>A place with nothing to see goes slowly the way of its neighbours.</summary>
    private const float Even = 0.06f;
    /// <summary>How quickly the matching of light follows a change (a part of the difference each picture).</summary>
    private const float LightFollow = 0.1f;
    /// <summary>The most the matching changes a lens: its brightness by this part, its colour by this many levels.</summary>
    internal const float MaxGain = 0.12f, MaxColour = 6;
    /// <summary>Across the seam the lenses are moved whole up to this far from it, then less, until nothing (degrees).</summary>
    private const double ShiftWhole = 3, ShiftEnd = 30;
    /// <summary>The matching of light at one place of the seam fades out this far from it (degrees).</summary>
    private const double LightEnd = 40;
    /// <summary>
    /// The rings of a lens's edge: from a little beyond the seam to this far inside (degrees, one a degree), each
    /// looked at this far along the seam to each side of a place.
    /// </summary>
    private const int RingFrom = -2, RingEnd = 16, Rings = RingEnd - RingFrom + 1;
    private const double RingAlong = 12.5, RingAlongStep = 0.5;
    /// <summary>
    /// The most a ring's colour differs from the next one by the lens (levels): more is something in the picture
    /// (the horizon running along the seam), not the lens.
    /// </summary>
    private const float RingMost = 1;
    /// <summary>
    /// Where the lenses differ by more than this from what they differ by all around (brightness as a part, colour in
    /// levels), they do not see the same thing: nothing is learnt about their light there.
    /// </summary>
    private const float SameLuma = 0.25f, SameColour = 5;

    private static readonly int Columns = (int)Math.Round(2 * Along / AlongStep) + 1;
    private static readonly int ColourRows = (int)Math.Round(0.5 / Step);

    /// <summary>How far apart the lenses show the same thing at each place (degrees across the seam, lens 1 against lens 0).</summary>
    private readonly float[] shift = new float[Places];
    /// <summary>
    /// Lens 1 against lens 0 all around the seam (the lenses' own exposure): brightness (logarithm of the ratio) and
    /// the two colour planes (levels); and what each place differs by beyond that.
    /// </summary>
    private readonly float[] everywhere = new float[3];
    private readonly float[][] light = [new float[Places], new float[Places], new float[Places]];
    /// <summary>The tint of each lens's edge: lens, colour plane, then place and ring (levels over the lens further in).</summary>
    private readonly float[][][] tint = [[new float[Places * Rings], new float[Places * Rings]], [new float[Places * Rings], new float[Places * Rings]]];
    private bool started;

    /// <summary>How far apart the lenses are at a place (degrees), for tests.</summary>
    internal float ShiftAt(int place) => shift[place];

    /// <summary>
    /// Takes a picture (both lenses side by side, YUV 4:2:0): where the lenses meet now and how their light differs.
    /// </summary>
    public void Take(byte[] input, int inWidth, int inHeight, int lens, LensModel? model)
    {
        Tints(input, inWidth, inHeight, lens, model);
        var residual = new float[Places];
        var weight = new float[Places];
        var now = new float[3][] { new float[Places], new float[Places], new float[Places] };
        var sure = new float[Places];
        for (var round = started ? 1 : FirstRounds + FirstWideRounds; round > 0; round--)
        {
            var (across, search) = round > FirstRounds ? (FirstAcross, FirstSearch) : (Across, Search);
            Parallel.For(0, Places, k => Compare(input, inWidth, inHeight, lens, model, k, across, search, residual, weight, now, sure));
            var smooth = Smooth(residual, weight, 1.5, 0.3f);
            var follow = started ? Follow : FirstFollow;
            for (var k = 0; k < Places; k++) shift[k] = Math.Clamp(shift[k] + follow * smooth[k], -MaxShift, MaxShift);
            var even = Smooth(shift, null, 2, 0);
            for (var k = 0; k < Places; k++) shift[k] += Even * (even[k] - shift[k]);
        }
        // Without the tint of the edges, which is taken away from each lens by itself.
        for (var c = 1; c < 3; c++)
            for (var k = 0; k < Places; k++) now[c][k] -= tint[1][c - 1][k * Rings - RingFrom] - tint[0][c - 1][k * Rings - RingFrom];
        // What the lenses differ by all around: as at most places where they see the same.
        var all = new float[3];
        for (var c = 0; c < 3; c++)
        {
            var seen = Enumerable.Range(0, Places).Where(k => sure[k] >= 1).Select(k => now[c][k]).Order().ToArray();
            all[c] = seen.Length >= Places / 6 ? seen[seen.Length / 2] : everywhere[c];
        }
        for (var k = 0; k < Places; k++)
            if (Math.Abs(now[0][k] - all[0]) > SameLuma || Math.Abs(now[1][k] - all[1]) > SameColour || Math.Abs(now[2][k] - all[2]) > SameColour) sure[k] = 0;
        for (var c = 0; c < 3; c++)
        {
            // A place where they do not see the same takes it from the others.
            for (var k = 0; k < Places; k++) now[c][k] -= all[c];
            var smooth = Smooth(now[c], sure, 2, 0.5f);
            for (var k = 0; k < Places; k++) light[c][k] += (smooth[k] - light[c][k]) * (started ? LightFollow : 1);
            everywhere[c] += (all[c] - everywhere[c]) * (started ? LightFollow : 1);
        }
        started = true;
    }

    /// <summary>
    /// The tint of the lenses' edges: at each place the colour of a ring against the next one further in (the middle
    /// one of the differences along that piece of the edge: what is in the picture differs here and there, the
    /// lens's tint all along), summed up from inside.
    /// </summary>
    private void Tints(byte[] input, int inWidth, int inHeight, int lens, LensModel? model)
    {
        var samples = (int)Math.Round(2 * RingAlong / RingAlongStep) + 1;
        var steps = new float[2][][];
        for (var l = 0; l < 2; l++) steps[l] = [new float[Places * Rings], new float[Places * Rings]];
        int half = lens / 2, halfHeight = inHeight / 2, halfWidth = inWidth / 2;
        var planes = new[] { inWidth * inHeight, inWidth * inHeight + halfWidth * halfHeight };
        Parallel.For(0, 2 * Places, n =>
        {
            var (l, k) = (n / Places, n % Places);
            var values = new float[2][] { new float[Rings * samples], new float[Rings * samples] };
            var seen = new bool[Rings * samples];
            for (var i = 0; i < samples; i++)
            {
                var alpha = (k * 360.0 / Places - RingAlong + i * RingAlongStep) * Degree;
                for (var r = 0; r < Rings; r++)
                {
                    var beta = (RingFrom + r) * Degree * (l == 0 ? 1 : -1);
                    var (u, v) = Fisheye360.InLens(l, Math.Cos(alpha) * Math.Cos(beta), Math.Sin(alpha) * Math.Cos(beta), Math.Sin(beta), model);
                    int x = (int)(u * half), y = (int)(v * halfHeight);
                    if (x < 1 || y < 1 || x >= half - 1 || y >= halfHeight - 1) continue;
                    seen[r * samples + i] = true;
                    for (var c = 0; c < 2; c++)
                    {
                        var o = planes[c] + y * halfWidth + l * half + x;
                        var sum = 0;
                        for (var dy = -1; dy <= 1; dy++)
                            for (var dx = -1; dx <= 1; dx++)
                                sum += input[o + dy * halfWidth + dx];
                        values[c][r * samples + i] = sum / 9f;
                    }
                }
            }
            var differences = new float[samples];
            for (var c = 0; c < 2; c++)
                for (var r = 0; r < Rings - 1; r++)
                {
                    var count = 0;
                    for (var i = 0; i < samples; i++)
                        if (seen[r * samples + i] && seen[(r + 1) * samples + i])
                            differences[count++] = values[c][r * samples + i] - values[c][(r + 1) * samples + i];
                    if (count < samples / 2) continue;
                    Array.Sort(differences, 0, count);
                    steps[l][c][k * Rings + r] = Math.Clamp(differences[count / 2], -RingMost, RingMost);
                }
        });
        var column = new float[Places];
        for (var l = 0; l < 2; l++)
            for (var c = 0; c < 2; c++)
            {
                for (var r = 0; r < Rings - 1; r++)
                {
                    for (var k = 0; k < Places; k++) column[k] = steps[l][c][k * Rings + r];
                    var smooth = Smooth(column, null, 2, 0);
                    for (var k = 0; k < Places; k++) steps[l][c][k * Rings + r] = smooth[k];
                }
                for (var k = 0; k < Places; k++)
                {
                    float sum = 0;
                    for (var r = Rings - 2; r >= 0; r--)
                    {
                        sum = Math.Clamp(sum + steps[l][c][k * Rings + r], -MaxColour, MaxColour);
                        tint[l][c][k * Rings + r] += (sum - tint[l][c][k * Rings + r]) * (started ? LightFollow : 1);
                    }
                }
            }
    }

    /// <summary>
    /// One place of the seam: a strip of lens 0 looked for in lens 1 across the seam (how far from where they are
    /// put together now, and how surely), and the light of both on it.
    /// </summary>
    private void Compare(byte[] input, int inWidth, int inHeight, int lens, LensModel? model, int k, double across, double search,
        float[] residual, float[] weight, float[][] now, float[] sure)
    {
        residual[k] = weight[k] = sure[k] = 0;
        for (var c = 0; c < 3; c++) now[c][k] = 0;
        var half = shift[k] / 2;
        var rows = (int)Math.Round(2 * across / Step) + 1;
        var steps = (int)Math.Round(search / Step);
        var wide = rows + 2 * steps;
        var a = new float[Columns * rows];
        var b = new float[Columns * wide];
        var colour = new double[4];
        var colours = 0;
        var chroma = inWidth * inHeight;
        var chromaSize = inWidth / 2 * (inHeight / 2);
        for (var i = 0; i < Columns; i++)
        {
            var alpha = (k * 360.0 / Places - Along + i * AlongStep) * Degree;
            var (cos, sin) = (Math.Cos(alpha), Math.Sin(alpha));
            for (var j = 0; j < wide; j++)
            {
                // Lens 1 half the shift to its side of the seam, and the search around; lens 0 half to the other side.
                var beta1 = (-across - search + j * Step + half) * Degree;
                var (u1, v1) = Fisheye360.InLens(1, cos * Math.Cos(beta1), sin * Math.Cos(beta1), Math.Sin(beta1), model);
                var (x1, y1) = ((float)(u1 * lens), (float)(v1 * inHeight));
                if (Luma(input, inWidth, inHeight, lens, lens, x1, y1) is not { } value1) return;
                b[i * wide + j] = value1;
                var row = j - steps;
                if (row < 0 || row >= rows) continue;
                var beta0 = (-across + row * Step - half) * Degree;
                var (u0, v0) = Fisheye360.InLens(0, cos * Math.Cos(beta0), sin * Math.Cos(beta0), Math.Sin(beta0), model);
                var (x0, y0) = ((float)(u0 * lens), (float)(v0 * inHeight));
                if (Luma(input, inWidth, inHeight, 0, lens, x0, y0) is not { } value0) return;
                a[i * rows + row] = value0;
                // The colour right on the seam only: a little beyond it each lens ends in a blue rim.
                if (i % 2 != 0 || row % 2 != 0 || Math.Abs(row - rows / 2) > ColourRows) continue;
                var c0 = (int)y0 / 2 * (inWidth / 2) + (int)x0 / 2;
                var c1 = (int)y1 / 2 * (inWidth / 2) + (lens + (int)x1) / 2;
                colour[0] += input[chroma + c0];
                colour[1] += input[chroma + chromaSize + c0];
                colour[2] += input[chroma + c1];
                colour[3] += input[chroma + chromaSize + c1];
                colours++;
            }
        }
        var (mean, spread) = MeanAndSpread(a, Columns, rows, 0, rows);
        var match = new double[2 * steps + 1];
        var best = 0;
        double level1 = 0;
        for (var m = 0; m <= 2 * steps; m++)
        {
            var (otherMean, otherSpread) = MeanAndSpread(b, Columns, wide, m, rows);
            if (m == steps) level1 = otherMean;
            if (spread < 0.5 || otherSpread < 0.5) { match[m] = 0; continue; }
            double sum = 0;
            for (var i = 0; i < Columns; i++)
                for (var j = 0; j < rows; j++)
                    sum += (a[i * rows + j] - mean) * (b[i * wide + m + j] - otherMean);
            match[m] = sum / (Columns * rows) / (spread * otherSpread);
            if (match[m] > match[best]) best = m;
        }
        // Found only where it is found at one place: along an even slope of light (a cloud's edge in the fog) any
        // place is as good as another.
        var away = (int)Math.Round(Sharp / Step);
        var beside = Math.Max(best >= away ? match[best - away] : -1, best + away <= 2 * steps ? match[best + away] : -1);
        if (spread >= MinTexture && match[best] >= MinMatch && match[best] - beside >= MinSharp)
        {
            // Between the steps: the top of the curve through the best one and its neighbours.
            double fine = 0;
            if (best > 0 && best < 2 * steps)
            {
                var bend = match[best - 1] - 2 * match[best] + match[best + 1];
                if (bend < -1e-9) fine = Math.Clamp(0.5 * (match[best - 1] - match[best + 1]) / bend, -0.5, 0.5);
            }
            residual[k] = (float)((best - steps + fine) * Step);
            weight[k] = (float)((match[best] - MinMatch) / (1 - MinMatch) + 0.1);
        }
        if (colours == 0 || mean < 8 || level1 < 8) return;
        now[0][k] = (float)Math.Log(level1 / mean);
        now[1][k] = (float)((colour[2] - colour[0]) / colours);
        now[2][k] = (float)((colour[3] - colour[1]) / colours);
        // Both see the same there (found, or nothing but snow or sky): that is the lenses' light. Something close
        // that each sees differently (the hand holding the camera) tells little.
        sure[k] = spread < MinTexture || match[steps] >= MinMatch ? 1 : 0.1f;
    }

    private static (double Mean, double Spread) MeanAndSpread(float[] values, int columns, int rows, int from, int count)
    {
        double sum = 0, squares = 0;
        for (var i = 0; i < columns; i++)
            for (var j = from; j < from + count; j++)
            {
                var v = values[i * rows + j];
                sum += v;
                squares += v * v;
            }
        var n = columns * count;
        var mean = sum / n;
        return (mean, Math.Sqrt(Math.Max(0, squares / n - mean * mean)));
    }

    /// <summary>Bilinear in one lens of the side by side picture; null outside of it.</summary>
    private static float? Luma(byte[] input, int inWidth, int inHeight, int left, int lens, float x, float y)
    {
        x -= 0.5f;
        y -= 0.5f;
        if (x < 0 || y < 0 || x >= lens - 1 || y >= inHeight - 1) return null;
        int x0 = (int)x, y0 = (int)y;
        float fx = x - x0, fy = y - y0;
        var o = y0 * inWidth + left + x0;
        return (input[o] * (1 - fx) + input[o + 1] * fx) * (1 - fy) + (input[o + inWidth] * (1 - fx) + input[o + inWidth + 1] * fx) * fy;
    }

    /// <summary>
    /// Values around the seam evened out with their neighbours (a bell this many places wide), each counting by its
    /// weight; calm pulls towards nothing where the neighbourhood has little weight.
    /// </summary>
    private static float[] Smooth(float[] values, float[]? weights, double sigma, float calm)
    {
        var reach = (int)Math.Ceiling(sigma * 3);
        var result = new float[Places];
        for (var k = 0; k < Places; k++)
        {
            double sum = 0, total = 0;
            for (var d = -reach; d <= reach; d++)
            {
                var j = ((k + d) % Places + Places) % Places;
                var w = Math.Exp(-d * d / (2 * sigma * sigma)) * (weights?[j] ?? 1);
                sum += w * values[j];
                total += w;
            }
            result[k] = total + calm > 0 ? (float)(sum / (total + calm)) : 0;
        }
        return result;
    }

    /// <summary>
    /// For a direction in the lenses' own space (z along lens 0): how far each lens is moved across the seam there
    /// (radians: lens 0 looks at the direction turned by -Half towards lens 1's side, lens 1 by +Half), what
    /// brings lens 0 to the middle of the two in brightness (as a part; lens 1 the opposite), and what is added
    /// to each lens's colour planes (levels).
    /// </summary>
    public (float Half, float Luma, float U0, float V0, float U1, float V1) At(double x, double y, double z)
    {
        var across = Math.Asin(Math.Clamp(z, -1, 1)) / Degree;
        var beta = Math.Abs(across);
        var place = Math.Atan2(y, x) / Degree * Places / 360;
        if (place < 0) place += Places;
        var k = (int)place % Places;
        var next = (k + 1) % Places;
        var f = (float)(place - Math.Floor(place));
        float Here(float[] values) => values[k] * (1 - f) + values[next] * f;
        var moved = beta >= ShiftEnd ? 0 : beta <= ShiftWhole ? 1 : (float)(0.5 + 0.5 * Math.Cos(Math.PI * (beta - ShiftWhole) / (ShiftEnd - ShiftWhole)));
        var near = beta >= LightEnd ? 0 : (float)(0.5 + 0.5 * Math.Cos(Math.PI * beta / LightEnd));
        float Middle(int c, float most) => Math.Clamp((everywhere[c] + Here(light[c]) * near) / 2, -most, most);
        // The tint of a lens's edge at this distance into the lens (beyond the seam: as on its last ring).
        float Tint(int l, int c)
        {
            var ring = Math.Max((l == 0 ? across : -across) - RingFrom, 0);
            if (ring >= Rings - 1) return 0;
            var r = (int)ring;
            var fr = (float)(ring - r);
            float Ring(int place) => tint[l][c][place * Rings + r] * (1 - fr) + tint[l][c][place * Rings + r + 1] * fr;
            return Ring(k) * (1 - f) + Ring(next) * f;
        }
        var (u, v) = (Middle(1, MaxColour), Middle(2, MaxColour));
        return ((float)(Here(shift) / 2 * moved * Degree), Middle(0, MaxGain), u - Tint(0, 0), v - Tint(0, 1), -u - Tint(1, 0), -v - Tint(1, 1));
    }
}
