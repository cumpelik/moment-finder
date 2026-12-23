using MomentFinder.People;

namespace MomentFinder.Memories;

/// <summary>Where the view of a 360 video looks in one picture: yaw and pitch of its middle, its horizontal field of view (degrees).</summary>
public readonly record struct Camera(double Yaw, double Pitch, double Fov);

/// <summary>
/// A view that follows people through a 360 video, the way a camera operator would: turned to the person, close
/// enough that they are about half of the picture's height, wider when several of them are together (they all
/// fit), never jerky. Worked out from the paths the people analysis stored (a box on the sphere about once a second,
/// see PeopleAnalyzer); between two of them the person is assumed to move evenly.
/// </summary>
public static class Follow360
{
    /// <summary>The narrowest and the widest view (narrower: the picture of the lens gets blurry; wider: it bends).</summary>
    public const double MinFov = 55, MaxFov = 110;
    /// <summary>Before anybody is seen: ahead, a little down, wide.</summary>
    public static readonly Camera Ahead = new(0, -10, 90);
    /// <summary>The person is about this part of the view's height.</summary>
    private const double PersonShare = 0.45;
    /// <summary>Others this close to the followed person are in the picture with them; from NearDeg on fully.</summary>
    private const double TogetherDeg = 45, NearDeg = 25;
    /// <summary>The followed person counts as this many others where the view looks.</summary>
    private const double LeadWeight = 2;
    /// <summary>Room around the people at the sides of the view.</summary>
    private const double MarginDeg = 10;
    /// <summary>How quickly the view turns and zooms after them (seconds): calm, as a hand on a camera.</summary>
    private const double TurnSeconds = 0.5, ZoomSeconds = 1.0;
    private const double Aspect = 16.0 / 9;
    /// <summary>
    /// Somebody too near to fit the widest view (the one holding the camera) is shown from the head down, this
    /// much above the head: a face and shoulders, not the middle of a jacket.
    /// </summary>
    private const double HeadRoomDeg = 6;

    /// <summary>A person's path: their box on the equirectangular map (0..1) at the analyzed moments, in time order.</summary>
    public sealed record PersonPath(IReadOnlyList<TrackBox> Boxes);

    /// <summary>
    /// The view for each picture from startMs on (frames pictures at fps). people[lead] is the one followed (lead
    /// -1: the one seen most and biggest in that time); the others come into the picture while they are near.
    /// </summary>
    public static List<Camera> Path(IReadOnlyList<PersonPath> people, int startMs, int frames, int fps, int intervalMs, int lead = -1)
    {
        var hold = Math.Max(intervalMs, 1000);
        var maxGap = Math.Max(4000, 3 * intervalMs);
        var at = new (double Yaw, double Pitch, double W, double H)?[people.Count, frames];
        var worth = new double[people.Count];
        for (var p = 0; p < people.Count; p++)
            for (var f = 0; f < frames; f++)
                if (Where(people[p].Boxes, startMs + f * 1000.0 / fps, hold, maxGap) is { } box)
                {
                    at[p, f] = box;
                    worth[p] += Math.Min(1, box.H / 36);
                }
        if (lead < 0 || lead >= people.Count) lead = people.Count == 0 ? -1 : Array.IndexOf(worth, worth.Max());

        var raw = new Camera[frames];
        var last = Ahead;
        var any = false;
        for (var f = 0; f < frames; f++)
        {
            // The followed person; when they are not seen for a moment, whoever is.
            var anchor = lead >= 0 && at[lead, f] != null ? lead : Enumerable.Range(0, people.Count).Where(p => at[p, f] != null)
                .OrderByDescending(p => worth[p]).DefaultIfEmpty(-1).First();
            if (anchor < 0)
            {
                raw[f] = last;
                continue;
            }
            var a = at[anchor, f]!.Value;
            // The others are in the picture by how near they are: fully when close, not at all when far, in between
            // gradually, so somebody coming near widens and turns the view smoothly, not at once.
            var near = new List<(double Yaw, double Pitch, double W, double H, double Weight)> { (0, a.Pitch, a.W, a.H, LeadWeight) };
            for (var p = 0; p < people.Count; p++)
            {
                if (p == anchor || at[p, f] is not { } b) continue;
                var dyaw = Turn(b.Yaw - a.Yaw);
                var apart = Math.Max(Math.Abs(dyaw), Math.Abs(b.Pitch - a.Pitch));
                var weight = Math.Clamp((TogetherDeg - apart) / (TogetherDeg - NearDeg), 0, 1);
                if (weight > 0) near.Add((dyaw, b.Pitch, b.W, b.H, weight));
            }
            var total = near.Sum(n => n.Weight);
            var aimYaw = near.Sum(n => n.Yaw * n.Weight) / total;
            var aimPitch = near.Sum(n => n.Pitch * n.Weight) / total;
            // How wide the view must be for the followed person, and for each other one fully in the picture: the
            // view widens towards that by their weight.
            double Need(double yaw, double pitch, double w, double h) =>
                Math.Max(2 * (Math.Abs(yaw - aimYaw) + w / 2 + MarginDeg),
                    HorizontalOf(Math.Max(h / PersonShare, 2 * (Math.Abs(pitch - aimPitch) + h / 2 + MarginDeg))));
            var own = Need(0, a.Pitch, a.W, a.H);
            var fov = own;
            foreach (var n in near.Skip(1))
                fov = Math.Max(fov, own + Math.Min(1, n.Weight) * (Need(n.Yaw, n.Pitch, n.W, n.H) - own));
            fov = Math.Clamp(fov, MinFov, MaxFov);
            // The followed person's head stays in the picture: who does not fit is seen from the head down.
            aimPitch = Math.Max(aimPitch, a.Pitch + a.H / 2 + HeadRoomDeg - VerticalOf(fov) / 2);
            last = new Camera(a.Yaw + aimYaw, aimPitch, fov);
            if (!any)
            {
                // The time before the first sight looks where they will be.
                for (var g = 0; g < f; g++) raw[g] = last;
                any = true;
            }
            raw[f] = last;
        }
        return Smooth(raw, fps);
    }

    /// <summary>The box of a path at a moment (degrees: middle yaw and pitch, width, height), or null when the person is not there.</summary>
    internal static (double Yaw, double Pitch, double W, double H)? Where(IReadOnlyList<TrackBox> boxes, double ms, int hold, int maxGap)
    {
        if (boxes.Count == 0 || ms < boxes[0].TimeMs - hold || ms > boxes[^1].TimeMs + hold) return null;
        var after = 0;
        while (after < boxes.Count && boxes[after].TimeMs < ms) after++;
        if (after == 0) return Degrees(boxes[0]);
        if (after == boxes.Count) return Degrees(boxes[^1]);
        var (p, n) = (boxes[after - 1], boxes[after]);
        // Lost for long between two sights: where they went is not known.
        if (n.TimeMs - p.TimeMs > maxGap)
            return ms - p.TimeMs <= hold ? Degrees(p) : n.TimeMs - ms <= hold ? Degrees(n) : null;
        var k = (ms - p.TimeMs) / Math.Max(1, n.TimeMs - p.TimeMs);
        var (a, b) = (Degrees(p), Degrees(n));
        return (a.Yaw + Turn(b.Yaw - a.Yaw) * k, a.Pitch + (b.Pitch - a.Pitch) * k, a.W + (b.W - a.W) * k, a.H + (b.H - a.H) * k);
    }

    private static (double Yaw, double Pitch, double W, double H) Degrees(TrackBox b) =>
        (((b.X + b.W / 2) - 0.5) * 360, (0.5 - (b.Y + b.H / 2)) * 180, b.W * 360, b.H * 180);

    /// <summary>An angle as the shortest turn, -180..180.</summary>
    internal static double Turn(double degrees) => ((degrees % 360) + 540) % 360 - 180;

    /// <summary>How wide a view this high is; a height no view has (somebody right at the camera) gives the widest there is.</summary>
    internal static double HorizontalOf(double vfov) =>
        2 * Math.Atan(Math.Tan(Math.Min(vfov, 170) * Math.PI / 360) * Aspect) * 180 / Math.PI;

    internal static double VerticalOf(double fov) =>
        2 * Math.Atan(Math.Tan(fov * Math.PI / 360) / Aspect) * 180 / Math.PI;

    /// <summary>The view that follows one person by themself, by their size (degrees): how wide and how high it is.</summary>
    internal static (double Fov, double VerticalFov) ViewOf(double width, double height)
    {
        var fov = Math.Clamp(Math.Max(width + 2 * MarginDeg, HorizontalOf(Math.Max(height / PersonShare, height + 2 * MarginDeg))), MinFov, MaxFov);
        return (fov, VerticalOf(fov));
    }

    /// <summary>
    /// Calm, without a lag: smoothed forward and then backward through the shot, so the view starts turning a little
    /// before the person moves, as one who knows where they go.
    /// </summary>
    internal static List<Camera> Smooth(Camera[] raw, int fps)
    {
        if (raw.Length == 0) return [];
        // The yaw without its jumps from 180 to -180.
        var yaw = new double[raw.Length];
        yaw[0] = raw[0].Yaw;
        for (var i = 1; i < raw.Length; i++) yaw[i] = yaw[i - 1] + Turn(raw[i].Yaw - yaw[i - 1]);
        var pitch = raw.Select(c => c.Pitch).ToArray();
        var fov = raw.Select(c => c.Fov).ToArray();
        Both(yaw, TurnSeconds * fps);
        Both(pitch, TurnSeconds * fps);
        Both(fov, ZoomSeconds * fps);
        return Enumerable.Range(0, raw.Length)
            .Select(i => new Camera(Turn(yaw[i]), Math.Clamp(pitch[i], -60, 45), Math.Clamp(fov[i], MinFov, MaxFov))).ToList();

        static void Both(double[] v, double frames)
        {
            var k = 1 - Math.Exp(-1 / Math.Max(1, frames));
            for (var i = 1; i < v.Length; i++) v[i] = v[i - 1] + (v[i] - v[i - 1]) * k;
            for (var i = v.Length - 2; i >= 0; i--) v[i] = v[i + 1] + (v[i] - v[i + 1]) * k;
        }
    }
}
