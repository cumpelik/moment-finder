using System.Collections.Concurrent;
using System.Numerics;
using MomentFinder.Library;
using MomentFinder.Media;

namespace MomentFinder.Memories;

/// <summary>A jump: when the camera left the ground (ms in the video) and how long it was in the air.</summary>
public readonly record struct Jump(int TakeOffMs, int AirMs);

/// <summary>
/// What the motion sensors of a 360 camera tell about a ride, without looking at the picture: the jumps (the camera
/// falls freely: it feels almost no weight), and how hard the ride is in each second (how much the snow shakes it:
/// standing about 0.05, a calm ride 0.2, a fast one 0.4 and more).
/// </summary>
public sealed record Ride360(IReadOnlyList<Jump> Jumps, double[] Shaking)
{
    /// <summary>
    /// In the air the camera feels less than this part of its weight, for at least MinAirMs. Short turns weigh
    /// the skis off for 150 to 230 ms between two turns (measured on a ride with short turns): not a jump.
    /// </summary>
    private const double AirG = 0.45, DeepAirG = 0.3;
    private const int MinAirMs = 300;
    /// <summary>The camera in the hand at the start and at the end (switched on, put away): no jumps there.</summary>
    private const double EdgeSeconds = 0.7;

    private static readonly ConcurrentDictionary<string, Ride360?> Known = new();

    /// <summary>The ride of a 360 video whose original is on this computer (not only a placeholder of a cloud folder); null otherwise.</summary>
    public static Ride360? Of(MediaItem item)
    {
        if (Cloud.MediaFiles.LocalNow(item) is not { } path || !FullyHere(path)) return null;
        return Known.GetOrAdd($"{path}|{item.Size}|{item.Mtime}", _ => Insta360Motion.Samples(path) is { } s ? Find(s.Seconds, s.Accel) : null);
    }

    /// <summary>The file's content is here (a folder synced from a cloud may hold only its name until it is opened).</summary>
    private static bool FullyHere(string path)
    {
        try
        {
            const FileAttributes recallOnOpen = (FileAttributes)0x40000, recallOnDataAccess = (FileAttributes)0x400000;
            return File.Exists(path) && (File.GetAttributes(path) & (FileAttributes.Offline | recallOnOpen | recallOnDataAccess)) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The ride from the samples (seconds in the video, acceleration in g with gravity about 1).</summary>
    internal static Ride360 Find(double[] seconds, Vector3[] accel)
    {
        var n = seconds.Length;
        if (n < 2) return new Ride360([], []);
        var rate = (n - 1) / Math.Max(1e-6, seconds[^1] - seconds[0]);
        // How heavy it feels, over 20 ms (single samples shake).
        var weight = new double[n];
        var window = Math.Max(1, (int)(rate * 0.02));
        var sum = 0.0;
        for (var i = 0; i < n; i++)
        {
            sum += accel[i].Length();
            if (i >= window) sum -= accel[i - window].Length();
            weight[i] = sum / Math.Min(i + 1, window);
        }

        // The moments of little weight; two of them less than 80 ms apart are one (a ski touching a bump in the air).
        var light = new List<(int From, int To)>();
        for (var i = 0; i < n; i++)
        {
            if (weight[i] >= AirG) continue;
            var end = i;
            while (end + 1 < n && weight[end + 1] < AirG) end++;
            if (light.Count > 0 && seconds[i] - seconds[light[^1].To] < 0.08) light[^1] = (light[^1].From, end);
            else light.Add((i, end));
            i = end;
        }
        var jumps = new List<Jump>();
        foreach (var (from, to) in light)
        {
            var air = seconds[to] - seconds[from];
            var lowest = Enumerable.Range(from, to - from + 1).Min(k => weight[k]);
            if (air * 1000 >= MinAirMs && lowest < DeepAirG && seconds[from] >= seconds[0] + EdgeSeconds && seconds[to] <= seconds[^1] - EdgeSeconds)
                jumps.Add(new Jump((int)Math.Round(seconds[from] * 1000), (int)Math.Round(air * 1000)));
        }

        // The shaking of each second: how much the weight changes around its own average.
        var count = Math.Max(0, (int)Math.Ceiling(seconds[^1]));
        var shaking = new double[count];
        for (int s = 0, i = 0; s < count; s++)
        {
            while (i < n && seconds[i] < s) i++;
            var from = i;
            while (i < n && seconds[i] < s + 1) i++;
            if (i - from < 2) continue;
            var mean = 0.0;
            for (var k = from; k < i; k++) mean += weight[k];
            mean /= i - from;
            var spread = 0.0;
            for (var k = from; k < i; k++) spread += (weight[k] - mean) * (weight[k] - mean);
            shaking[s] = Math.Sqrt(spread / (i - from));
        }
        return new Ride360(jumps, shaking);
    }

    /// <summary>How hard the ride is from startMs to endMs (the average shaking of those seconds).</summary>
    public double ShakingIn(int startMs, int endMs)
    {
        var from = Math.Clamp(startMs / 1000, 0, Shaking.Length);
        var to = Math.Clamp((endMs + 999) / 1000, from, Shaking.Length);
        return to > from ? Shaking[from..to].Average() : 0;
    }

    /// <summary>
    /// What a part of the ride adds to a scene's worth: standing about counts a little less, a fast ride a little
    /// more (0.85 to 1.15).
    /// </summary>
    public double Factor(int startMs, int endMs) => 0.85 + 0.3 * Math.Clamp((ShakingIn(startMs, endMs) - 0.1) / 0.35, 0, 1);

    /// <summary>The part of this length where the ride is hardest (its start, ms); -1 when nothing is known.</summary>
    public int Hardest(int lengthMs, long durationMs)
    {
        var seconds = Math.Max(1, lengthMs / 1000);
        var last = (int)Math.Min(Shaking.Length, durationMs / 1000) - seconds;
        if (last < 0) return -1;
        var best = -1;
        var bestValue = -1.0;
        for (var s = 0; s <= last; s++)
        {
            var value = Shaking.AsSpan(s, seconds).ToArray().Average();
            if (value > bestValue)
            {
                bestValue = value;
                best = s;
            }
        }
        return best * 1000;
    }
}
