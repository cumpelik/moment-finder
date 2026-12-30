using System.Runtime.InteropServices;
using System.Text;
using MomentFinder.Analysis;
using MomentFinder.People;

namespace MomentFinder.Sync;

/// <summary>
/// The people found in one photo or video, as one file for the other computers: every face and figure with what it
/// looks like and its small picture, which of them are one person, and the path of each person through a video.
/// Not who they are: that is what the people of the library say (facts), and it is the same everywhere already.
/// </summary>
public sealed record FoundPeople(IReadOnlyList<NewDetection> Detections, IReadOnlyList<NewTrackBox> Paths, IReadOnlyList<byte[]?> Crops)
{
    private static readonly byte[] Magic = "MFP1"u8.ToArray();
    /// <summary>At the end: a file cut short is not taken for a whole one.</summary>
    private static readonly byte[] End = "PEND"u8.ToArray();
    private const int Most = 1_000_000;

    public void Write(string path)
    {
        using var w = new BinaryWriter(File.Create(path), Encoding.UTF8);
        w.Write(Magic);
        w.Write(Detections.Count);
        for (var i = 0; i < Detections.Count; i++)
        {
            var d = Detections[i];
            w.Write((byte)d.Kind);
            w.Write(d.TimeMs);
            foreach (var v in new[] { d.X, d.Y, d.W, d.H, d.Score, d.Quality }) w.Write(v);
            w.Write(d.Track ?? -1);
            w.Write(d.LinkedIndex ?? -1);
            Bytes(w, PeopleRepository.ToBlob(d.Embedding));
            Bytes(w, Crops[i] ?? []);
        }
        w.Write(Paths.Count);
        foreach (var p in Paths)
        {
            w.Write(p.Track);
            w.Write(p.TimeMs);
            foreach (var v in new[] { p.X, p.Y, p.W, p.H }) w.Write(v);
        }
        w.Write(End);
    }

    /// <summary>Null when the file is damaged or not one of these.</summary>
    public static FoundPeople? Read(string path)
    {
        try
        {
            using var r = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual(Magic)) return null;
            var count = Count(r);
            var detections = new List<NewDetection>();
            var crops = new List<byte[]?>();
            for (var i = 0; i < count; i++)
            {
                var kind = (DetectionKind)r.ReadByte();
                var time = r.ReadInt32();
                var v = Floats(r, 6);
                var track = r.ReadInt32();
                var linked = r.ReadInt32();
                if (linked >= count) return null;
                detections.Add(new NewDetection(kind, time, v[0], v[1], v[2], v[3], v[4], v[5], PeopleRepository.FromBlob(Bytes(r)),
                    track < 0 ? null : track, linked < 0 ? null : linked));
                crops.Add(Bytes(r) is { Length: > 0 } crop ? crop : null);
            }
            var boxes = Count(r);
            var paths = new List<NewTrackBox>();
            for (var i = 0; i < boxes; i++)
            {
                var track = r.ReadInt32();
                var time = r.ReadInt32();
                var v = Floats(r, 4);
                paths.Add(new NewTrackBox(track, time, v[0], v[1], v[2], v[3]));
            }
            return r.ReadBytes(4).AsSpan().SequenceEqual(End) ? new FoundPeople(detections, paths, crops) : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return null;
        }
    }

    private static int Count(BinaryReader r) => r.ReadInt32() is >= 0 and <= Most and var n ? n : throw new InvalidDataException();

    private static float[] Floats(BinaryReader r, int count)
    {
        var values = new float[count];
        for (var i = 0; i < count; i++) values[i] = r.ReadSingle();
        return values;
    }

    private static void Bytes(BinaryWriter w, byte[] bytes)
    {
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    private static byte[] Bytes(BinaryReader r)
    {
        var length = r.ReadInt32();
        if (length < 0 || length > 50 * Most) throw new InvalidDataException();
        var bytes = r.ReadBytes(length);
        return bytes.Length == length ? bytes : throw new EndOfStreamException();
    }
}

/// <summary>
/// Who looks for the people of a photo or video in a shared library: only one computer does. Two facts under the
/// content's key say it, for a version of the analysis and the way the picture is turned:
/// <code>
/// people:&lt;version&gt;:&lt;rotation&gt;      "1": found, in the cloud for everybody ("0": the file there is no good)
/// people-by:&lt;version&gt;:&lt;rotation&gt;   "&lt;until when&gt;:&lt;computer&gt;": that computer has them, or looks for them now
/// </code>
/// </summary>
public static class SharedPeople
{
    /// <summary>A computer that looks for them now: when it is turned off meanwhile, another one goes on after this.</summary>
    public static readonly TimeSpan Working = TimeSpan.FromHours(6);
    /// <summary>A computer that found them already and has yet to send them (thousands of files, or it is off).</summary>
    public static readonly TimeSpan Ready = TimeSpan.FromDays(30);

    public static string Field(int version, int rotation) => $"people:{version}:{rotation}";
    public static string ByField(int version, int rotation) => $"people-by:{version}:{rotation}";

    /// <summary>13 digits, so the times compare as texts.</summary>
    public static string Time(DateTimeOffset at) => at.ToUnixTimeMilliseconds().ToString("D13", System.Globalization.CultureInfo.InvariantCulture);
    public static string By(TimeSpan howLong, string device) => $"{Time(DateTimeOffset.UtcNow + howLong)}:{device}";

    private const string Fact = "SELECT 1 FROM fact f WHERE f.obj='c:'||m.quick_hash||'-'||m.size AND f.field=";

    /// <summary>SQL, on media m with @peopleVersion: in the cloud, to be taken.</summary>
    public const string Given = $"EXISTS({Fact}'people:'||@peopleVersion||':'||m.rotation AND f.value='1')";

    /// <summary>SQL, on media m with @peopleVersion, @me and @now: another computer has them or looks for them.</summary>
    public const string WithAnother = $"EXISTS({Fact}'people-by:'||@peopleVersion||':'||m.rotation AND f.value>@now AND substr(f.value, 15)<>@me)";

    /// <summary>SQL, on media m with @peopleVersion and @soon: some computer said it has them (not only that it looks for them).</summary>
    public const string ReadySomewhere = $"EXISTS({Fact}'people-by:'||@peopleVersion||':'||m.rotation AND f.value>@soon)";

    /// <summary>SQL, on media m: its folder is shared with the other computers.</summary>
    public const string SharedFolder = """
        EXISTS(SELECT 1 FROM source s JOIN fact d ON d.obj='f:'||s.uid AND d.field='def' WHERE s.id=m.source_id
               AND NOT EXISTS(SELECT 1 FROM fact x WHERE x.obj=d.obj AND x.field='deleted' AND x.value='1'))
        """;
}
