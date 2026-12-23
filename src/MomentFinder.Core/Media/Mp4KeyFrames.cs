using System.Buffers.Binary;
using System.Text;

namespace MomentFinder.Media;

/// <summary>
/// Where the key frames of an MP4's video tracks lie in the file, from its index (the moov box) alone. A picture of
/// a video in the cloud is then a few small reads (the index, one key frame per track), not a player walking
/// through the file over the network: an Insta360 video's still took 15 s that way, most of it waiting on reads.
/// </summary>
public sealed class Mp4KeyFrames
{
    /// <summary>
    /// A video track: its samples (time in TimeScale units from the first, size, place in the file), which of them
    /// are key frames, and its codec's parameter sets (needed before a key frame can be decoded on its own).
    /// </summary>
    public sealed record Track(bool Hevc, int TimeScale, long[] Times, int[] Sizes, long[] Offsets, int[] Keys,
        byte[] ParameterSets, int LengthSize);

    public IReadOnlyList<Track> Video { get; }

    private Mp4KeyFrames(IReadOnlyList<Track> video) => Video = video;

    /// <summary>
    /// Where the index is, from the first bytes of the file: (offset, size) when they hold its header, (offset, 0)
    /// when only where the next box starts is known (an Insta360 file has the index after gigabytes of frames).
    /// </summary>
    public static (long Offset, long Size)? FindIndex(ReadOnlySpan<byte> head)
    {
        long pos = 0;
        while (pos + 16 <= head.Length)
        {
            var at = (int)pos;
            long size = BinaryPrimitives.ReadUInt32BigEndian(head[at..]);
            if (size == 1) size = (long)BinaryPrimitives.ReadUInt64BigEndian(head[(at + 8)..]);
            if (size < 8) return null;
            if (head.Slice(at + 4, 4).SequenceEqual("moov"u8)) return (pos, size);
            pos += size;
        }
        return pos >= head.Length ? (pos, 0) : null;
    }

    /// <summary>The video tracks in these bytes, which start with the moov box (and may go on past it); null when they do not.</summary>
    public static Mp4KeyFrames? Parse(byte[] bytes)
    {
        try
        {
            if (bytes.Length < 8 || !bytes.AsSpan(4, 4).SequenceEqual("moov"u8)) return null;
            var size = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (size < 8 || size > bytes.Length) return null;
            var tracks = new List<Track>();
            foreach (var (type, start, end) in Boxes(bytes, 8, (int)size))
                if (type == "trak" && VideoTrack(bytes, start, end) is { } track)
                    tracks.Add(track);
            return new Mp4KeyFrames(tracks);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The key frame nearest to that time (seconds from the first frame).</summary>
    public static int KeyNear(Track track, double seconds)
    {
        var target = (long)Math.Round(seconds * track.TimeScale);
        return track.Keys.MinBy(k => Math.Abs(track.Times[k] - target));
    }

    public static double Seconds(Track track, int sample) => track.Times[sample] / (double)track.TimeScale;

    /// <summary>
    /// A sample as an elementary stream ffmpeg reads by itself (hevc or h264): the parameter sets, then its
    /// pieces, each behind a start code instead of its length.
    /// </summary>
    public static byte[] AnnexB(Track track, ReadOnlySpan<byte> sample)
    {
        using var output = new MemoryStream();
        output.Write(track.ParameterSets);
        var pos = 0;
        while (pos + track.LengthSize <= sample.Length)
        {
            var length = 0;
            for (var i = 0; i < track.LengthSize; i++) length = (length << 8) | sample[pos + i];
            pos += track.LengthSize;
            if (length <= 0 || pos + length > sample.Length) break;
            output.Write(StartCode);
            output.Write(sample.Slice(pos, length));
            pos += length;
        }
        return output.ToArray();
    }

    private static readonly byte[] StartCode = [0, 0, 0, 1];

    private static Track? VideoTrack(byte[] b, int start, int end)
    {
        if (Child(b, start, end, "mdia") is not (var ms, var me)) return null;
        if (Child(b, ms, me, "hdlr") is not (var hs, var _) || Encoding.ASCII.GetString(b, hs + 8, 4) != "vide") return null;
        if (Child(b, ms, me, "mdhd") is not (var ds, var _)) return null;
        var timeScale = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(b[ds] == 1 ? ds + 20 : ds + 12));
        if (Child(b, ms, me, "minf") is not (var ns, var ne) || Child(b, ns, ne, "stbl") is not (var ss, var se)) return null;
        if (Child(b, ss, se, "stsd") is not (var sd, var sdEnd) || Codec(b, sd, sdEnd) is not (var hevc, var parameterSets, var lengthSize)) return null;
        if (Child(b, ss, se, "stts") is not (var ts, var _) || Child(b, ss, se, "stsz") is not (var zs, var _) ||
            Child(b, ss, se, "stsc") is not (var cs, var _)) return null;

        int U32(int at) => (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));

        // Sizes.
        var fixedSize = U32(zs + 4);
        var count = U32(zs + 8);
        var sizes = new int[count];
        for (var i = 0; i < count; i++) sizes[i] = fixedSize != 0 ? fixedSize : U32(zs + 12 + i * 4);

        // Times: runs of [count, duration].
        var times = new long[count];
        long time = 0;
        var sample = 0;
        for (var e = 0; e < U32(ts + 4) && sample < count; e++)
        {
            var (n, duration) = (U32(ts + 8 + e * 8), U32(ts + 12 + e * 8));
            for (var i = 0; i < n && sample < count; i++, sample++, time += duration) times[sample] = time;
        }

        // Places: chunks (stco, or co64 in big files) of samples one after another, how many in which chunk by stsc.
        long[] chunks;
        if (Child(b, ss, se, "stco") is (var co, _))
        {
            chunks = new long[U32(co + 4)];
            for (var i = 0; i < chunks.Length; i++) chunks[i] = (uint)U32(co + 8 + i * 4);
        }
        else if (Child(b, ss, se, "co64") is (var c6, _))
        {
            chunks = new long[U32(c6 + 4)];
            for (var i = 0; i < chunks.Length; i++) chunks[i] = (long)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(c6 + 8 + i * 8));
        }
        else return null;
        var runs = U32(cs + 4);
        var offsets = new long[count];
        sample = 0;
        for (var r = 0; r < runs; r++)
        {
            var first = U32(cs + 8 + r * 12) - 1;
            var perChunk = U32(cs + 12 + r * 12);
            var last = r + 1 < runs ? U32(cs + 8 + (r + 1) * 12) - 1 : chunks.Length;
            for (var c = first; c < last && c < chunks.Length; c++)
            {
                var offset = chunks[c];
                for (var i = 0; i < perChunk && sample < count; i++, sample++)
                {
                    offsets[sample] = offset;
                    offset += sizes[sample];
                }
            }
        }

        // Key frames (no stss: every sample is one).
        int[] keys;
        if (Child(b, ss, se, "stss") is (var ks, _))
        {
            keys = new int[U32(ks + 4)];
            for (var i = 0; i < keys.Length; i++) keys[i] = U32(ks + 8 + i * 4) - 1;
            keys = keys.Where(k => k >= 0 && k < count).ToArray();
        }
        else keys = Enumerable.Range(0, count).ToArray();
        if (count == 0 || keys.Length == 0 || timeScale <= 0) return null;
        return new Track(hevc, timeScale, times, sizes, offsets, keys, parameterSets, lengthSize);
    }

    /// <summary>The first sample description: hevc (hvcC) or h264 (avcC), its parameter sets with start codes.</summary>
    private static (bool Hevc, byte[] ParameterSets, int LengthSize)? Codec(byte[] b, int start, int end)
    {
        // Version and flags, the count, then the entry: [size, format], 78 bytes of a visual entry, its boxes.
        var entry = start + 8;
        var entryEnd = Math.Min(end, entry + (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(entry)));
        using var sets = new MemoryStream();
        void Add(int at, int length)
        {
            sets.Write(StartCode);
            sets.Write(b, at, length);
        }
        int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));
        if (Child(b, entry + 8 + 78, entryEnd, "hvcC") is (var h, _))
        {
            var pos = h + 23;
            for (var a = 0; a < b[h + 22]; a++)
            {
                var n = U16(pos + 1);
                pos += 3;
                for (var i = 0; i < n; i++)
                {
                    Add(pos + 2, U16(pos));
                    pos += 2 + U16(pos);
                }
            }
            return (true, sets.ToArray(), (b[h + 21] & 3) + 1);
        }
        if (Child(b, entry + 8 + 78, entryEnd, "avcC") is (var v, _))
        {
            var pos = v + 6;
            for (var i = 0; i < (b[v + 5] & 31); i++)
            {
                Add(pos + 2, U16(pos));
                pos += 2 + U16(pos);
            }
            var pictureSets = b[pos++];
            for (var i = 0; i < pictureSets; i++)
            {
                Add(pos + 2, U16(pos));
                pos += 2 + U16(pos);
            }
            return (false, sets.ToArray(), (b[v + 4] & 3) + 1);
        }
        return null;
    }

    private static (int Start, int End)? Child(byte[] b, int start, int end, string type)
    {
        foreach (var (t, s, e) in Boxes(b, start, end))
            if (t == type) return (s, e);
        return null;
    }

    /// <summary>The boxes from start to end: their type and where their content starts and ends.</summary>
    private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] b, int start, int end)
    {
        var pos = start;
        while (pos + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(pos));
            var header = 8;
            if (size == 1)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0) size = end - pos;
            if (size < header || pos + size > end) yield break;
            yield return (Encoding.ASCII.GetString(b, pos + 4, 4), pos + header, (int)(pos + size));
            pos += (int)size;
        }
    }
}
