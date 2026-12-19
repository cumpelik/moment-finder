using System.Globalization;
using System.Numerics;
using MomentFinder.Media;

namespace MomentFinder.Memories;

/// <summary>A beat of a piece of music: when (seconds), how strong (0..1), and where in its bar it is.</summary>
/// <param name="Downbeat">The first beat of a bar (of four).</param>
/// <param name="HalfBar">The first or the third beat of a bar.</param>
public readonly record struct Beat(double Seconds, double Strength, bool Downbeat, bool HalfBar);

/// <summary>
/// Where the beats of a piece of music are, so a movie can change its shots on them. The way the usual beat
/// trackers do it (Ellis 2007): how much the sound's spectrum rises from moment to moment (onsets), the tempo from
/// how that repeats, then the row of beats that falls on the strongest onsets while keeping to that tempo. The
/// bars are guessed: of the four ways to count four beats, the one whose first beats are the strongest.
/// </summary>
public static class Beats
{
    private const int Rate = 22050, Window = 1024, Hop = 512;
    private const double FramesPerSecond = (double)Rate / Hop;
    /// <summary>Tempos looked for, and the one most music is near.</summary>
    private const double SlowestBpm = 60, FastestBpm = 200, UsualBpm = 120;
    /// <summary>How strictly the beats keep to the tempo (the usual value of the trackers for onsets of this scale).</summary>
    private const double Tightness = 100;
    /// <summary>
    /// Onsets that rise less than this (a held tone, silence; music measured 4 to 250, a held tone 0.4) or repeat
    /// less than this (rain): no beat to go by.
    /// </summary>
    private const double MinRise = 1, MinClarity = 0.1;

    /// <summary>How far (seconds) a change of shots moves to get onto a beat.</summary>
    public const double Reach = 1.2;

    /// <summary>
    /// The beat a change of shots goes to, near when it would be (change, seconds of the music) and between earliest
    /// and latest: the first beat of a bar most, the third one next, any beat otherwise, a strong one more than a
    /// weak one, a near one more than a far one. Null: none there.
    /// </summary>
    public static Beat? Best(IReadOnlyList<Beat> beats, double change, double earliest, double latest)
    {
        Beat? best = null;
        var bestValue = double.NegativeInfinity;
        foreach (var beat in beats)
        {
            var off = Math.Abs(beat.Seconds - change);
            if (off > Reach || beat.Seconds < earliest || beat.Seconds > latest) continue;
            var value = (beat.Downbeat ? 1 : beat.HalfBar ? 0.6 : 0.3) * (0.5 + 0.5 * beat.Strength) - 0.4 * off / Reach;
            if (value > bestValue)
            {
                bestValue = value;
                best = beat;
            }
        }
        return best;
    }

    /// <summary>The beats of the first seconds of a file; empty when it cannot be read or has no beat.</summary>
    public static async Task<List<Beat>> OfAsync(string file, double seconds, CancellationToken ct)
    {
        if (!FFmpeg.IsAvailable) return [];
        using var p = FFmpeg.StartFfmpeg([
            "-v", "error", "-nostdin", "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", file,
            "-vn", "-ac", "1", "-ar", Rate.ToString(CultureInfo.InvariantCulture), "-f", "f32le", "-",
        ]);
        var errors = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var memory = new MemoryStream();
        try
        {
            await p.StandardOutput.BaseStream.CopyToAsync(memory, ct);
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }
        await errors;
        var samples = new float[memory.Length / 4];
        Buffer.BlockCopy(memory.GetBuffer(), 0, samples, 0, samples.Length * 4);
        return Find(samples);
    }

    /// <summary>The beats of mono sound at 22 050 samples a second.</summary>
    internal static List<Beat> Find(float[] samples)
    {
        var (onsets, rise) = Onsets(samples);
        if (onsets.Length < FramesPerSecond * 4 || rise < MinRise) return [];
        var (period, clarity) = Period(onsets);
        if (period <= 0 || clarity < MinClarity) return [];
        var frames = Track(onsets, period);
        if (frames.Count < 4) return [];

        // How strong each beat is: the strongest onset right at it, against the strong ones of the piece.
        var strength = frames.Select(f => Enumerable.Range(f - 2, 5).Where(i => i >= 0 && i < onsets.Length).Max(i => onsets[i])).ToArray();
        var top = strength.Order().ElementAt((int)(strength.Length * 0.9));
        if (top <= 0) top = 1;
        // The bars: which of the four beats counts as the first.
        var phase = Enumerable.Range(0, 4).MaxBy(ph => Enumerable.Range(0, frames.Count).Where(i => i % 4 == ph).Sum(i => strength[i]));
        return frames.Select((f, i) => new Beat((f * Hop + Window / 2.0) / Rate, Math.Min(1, strength[i] / top),
            i % 4 == phase, i % 2 == phase % 2)).ToList();
    }

    /// <summary>
    /// How much the sound rises in each moment (512 samples): the growth of the loudness (log) of each frequency,
    /// added up, without the slow changes (a song getting louder), scaled so a usual onset is about 1. Rise: how
    /// much they vary before that scaling.
    /// </summary>
    internal static (double[] Onsets, double Rise) Onsets(float[] samples)
    {
        var count = (samples.Length - Window) / Hop + 1;
        if (count < 2) return ([], 0);
        var hann = Enumerable.Range(0, Window).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Window)).ToArray();
        var bins = Window / 2 + 1;
        var before = new double[bins];
        var flux = new double[count];
        var buffer = new Complex[Window];
        for (var f = 0; f < count; f++)
        {
            for (var i = 0; i < Window; i++) buffer[i] = new Complex(samples[f * Hop + i] * hann[i], 0);
            Fft(buffer);
            var sum = 0.0;
            for (var b = 0; b < bins; b++)
            {
                var level = Math.Log(1 + 100 * buffer[b].Magnitude);
                if (f > 0 && level > before[b]) sum += level - before[b];
                before[b] = level;
            }
            flux[f] = sum;
        }
        // Without the slow changes: less the average of the second around, never below zero.
        var half = (int)FramesPerSecond / 2;
        var onsets = new double[count];
        var running = 0.0;
        for (var i = 0; i < Math.Min(count, half); i++) running += flux[i];
        for (var f = 0; f < count; f++)
        {
            if (f + half < count) running += flux[f + half];
            if (f - half - 1 >= 0) running -= flux[f - half - 1];
            var n = Math.Min(count - 1, f + half) - Math.Max(0, f - half) + 1;
            onsets[f] = Math.Max(0, flux[f] - running / n);
        }
        var mean = onsets.Average();
        var spread = Math.Sqrt(onsets.Average(v => (v - mean) * (v - mean)));
        if (spread <= 1e-9) return (new double[count], 0);
        for (var f = 0; f < count; f++) onsets[f] /= spread;
        return (onsets, spread);
    }

    /// <summary>
    /// The time between two beats (in onset frames, with fractions): where the onsets repeat most, preferring
    /// tempos near the usual one (a half or a double tempo repeats as well). Clarity: how much they repeat at
    /// it (0 not at all, 1 exactly); a period of 0: no tempo.
    /// </summary>
    internal static (double Period, double Clarity) Period(double[] onsets)
    {
        var shortest = (int)Math.Floor(FramesPerSecond * 60 / FastestBpm);
        var longest = (int)Math.Ceiling(FramesPerSecond * 60 / SlowestBpm);
        var n = onsets.Length;
        if (n < longest * 3) return (0, 0);
        // Softened over a few frames (an onset between two frames repeats at a period between two whole ones),
        // around its average.
        double[] kernel = [1, 2, 3, 2, 1];
        var soft = new double[n];
        for (var t = 0; t < n; t++)
            for (var k = -2; k <= 2; k++)
                if (t + k >= 0 && t + k < n) soft[t] += onsets[t + k] * kernel[k + 2] / 9;
        var mean = soft.Average();
        for (var t = 0; t < n; t++) soft[t] -= mean;
        var energy = soft.Sum(v => v * v) / n;
        if (energy <= 1e-12) return (0, 0);
        var repeat = new double[longest + 2];
        for (var lag = shortest - 1; lag <= longest + 1; lag++)
        {
            var sum = 0.0;
            for (var t = lag; t < n; t++) sum += soft[t] * soft[t - lag];
            repeat[lag] = sum / (n - lag) / energy;
        }
        var best = -1;
        var bestValue = 0.0;
        for (var lag = shortest; lag <= longest; lag++)
        {
            var bpm = FramesPerSecond * 60 / lag;
            var octaves = Math.Log2(bpm / UsualBpm);
            var value = repeat[lag] * Math.Exp(-0.5 * octaves * octaves);
            if (value > bestValue)
            {
                bestValue = value;
                best = lag;
            }
        }
        if (best < 0) return (0, 0);
        // Between whole frames: the top of the parabola through the best and its neighbours.
        var (a, b, c) = (repeat[best - 1], repeat[best], repeat[best + 1]);
        var bend = a - 2 * b + c;
        return (best + (bend < 0 ? Math.Clamp(0.5 * (a - c) / bend, -0.5, 0.5) : 0), b);
    }

    /// <summary>
    /// The beats (onset frames): the row of moments on strong onsets, each about a period after the one before; a
    /// step that is not the period costs more the further it is from it.
    /// </summary>
    internal static List<int> Track(double[] onsets, double period)
    {
        var n = onsets.Length;
        var score = new double[n];
        var from = new int[n];
        var shortest = Math.Max(1, (int)Math.Round(period / 2));
        var longest = (int)Math.Round(period * 2);
        for (var t = 0; t < n; t++)
        {
            var best = double.NegativeInfinity;
            var bestFrom = -1;
            for (var s = t - longest; s <= t - shortest; s++)
            {
                if (s < 0) continue;
                var off = Math.Log((t - s) / period);
                var value = score[s] - Tightness * off * off;
                if (value > best)
                {
                    best = value;
                    bestFrom = s;
                }
            }
            // A row that is worth less than nothing starts again here.
            if (best > 0)
            {
                score[t] = onsets[t] + best;
                from[t] = bestFrom;
            }
            else
            {
                score[t] = onsets[t];
                from[t] = -1;
            }
        }
        // The last beat: the best end of a row within the last period.
        var last = n - 1;
        for (var t = Math.Max(0, n - (int)Math.Ceiling(period)); t < n; t++)
            if (score[t] > score[last]) last = t;
        var beats = new List<int>();
        for (var t = last; t >= 0; t = from[t]) beats.Add(t);
        beats.Reverse();
        return beats;
    }

    /// <summary>A Fourier transform in place (the length a power of two).</summary>
    private static void Fft(Complex[] x)
    {
        var n = x.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (x[i], x[j]) = (x[j], x[i]);
        }
        for (var length = 2; length <= n; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var step = new Complex(Math.Cos(angle), Math.Sin(angle));
            for (var i = 0; i < n; i += length)
            {
                var w = Complex.One;
                for (var k = 0; k < length / 2; k++)
                {
                    var u = x[i + k];
                    var v = x[i + k + length / 2] * w;
                    x[i + k] = u + v;
                    x[i + k + length / 2] = u - v;
                    w *= step;
                }
            }
        }
    }
}
