using System.Net;
using System.Net.Http.Headers;
using MomentFinder.Library;

namespace MomentFinder.Media;

/// <summary>
/// A moment of a 360 video that lives in the cloud, without downloading the video (an Insta360 file has gigabytes):
/// both lenses at that moment read from the cloud gate, leveled with the camera's motion and its lens calibration,
/// which the camera keeps at the end of the file (only that end is read). Kept in a small cache.
/// <para>
/// Read in three rounds of reads at once, each small: the start and the end of the file (where its index is, the
/// list of the camera's records), then the index and the records needed, then one key frame of each lens, the one
/// nearest to the moment. ffmpeg reading the file itself over the network took 6 to 10 s, the end 6 s more. The
/// end and the index are kept: another moment of the same video is only the last round.
/// </para>
/// </summary>
public static class Still360
{
    private const long CacheLimit = 2L << 30;
    private const int LensSize = 2048;

    /// <summary>The end of an Insta360 file: the calibration lies in its last 512 KB, the motion in its trailer.</summary>
    private const int CalibrationTail = 512 * 1024;
    private const int MaxTail = 64 << 20;
    /// <summary>The first and the last bytes read: where the index is, the list of the camera's records.</summary>
    private const int Edge = 64 * 1024;
    private const int MaxIndex = 64 << 20;

    public static string? Dir { get; set; }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The picture and the time in the video it shows (the key frame nearest to the moment asked for).</summary>
    public sealed record Picture(DecodedImage Image, int AtMs);

    /// <summary>
    /// The leveled picture of everything around (equirectangular, BGRA) near that time; null when it cannot be read.
    /// Progress goes from 0 to 1 as the rounds come.
    /// </summary>
    public static async Task<Picture?> LoadAsync(MediaItem item, string url, int atMs, IProgress<double>? progress, CancellationToken ct)
    {
        try
        {
            if (await ReadAsync(item, url, atMs, progress, ct) is not var (still, tail)) return null;
            progress?.Report(0.9);
            var shownMs = int.TryParse(Path.GetFileNameWithoutExtension(still).Split('@')[^1], out var ms) ? ms : atMs;
            return await Task.Run(() =>
            {
                var lenses = ImageCodec.DecodeForDisplay(still, LensSize * 2, LensSize);
                if (lenses.Width != LensSize * 2 || lenses.Height != LensSize) return null;
                // The tail stands for the file: its calibration and motion are found from the end, as in the original.
                var model = Fisheye360.ModelOf(tail);
                var level = Fisheye360.LevelAt(tail, shownMs / 1000.0) ?? Rot3.Identity;
                var (width, height) = (LensSize * 2, LensSize);
                var picture = new byte[width * height * 4];
                Fisheye360.RenderEquirect(lenses.Bgra, LensSize, picture, width, height, model, level);
                return new Picture(new DecodedImage(picture, width, height), shownMs);
            }, ct);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException or ImageMagick.MagickException
                                       or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            Console.Error.WriteLine($"360 still of {item.FileName} failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// Both lenses at a moment (the key frame nearest to it), side by side, LensSize each: a JPEG in the cache, its
    /// path; null when it cannot be read. url: the gate that reads only what is asked.
    /// </summary>
    public static async Task<string?> LensesAsync(MediaItem item, string url, int atMs, CancellationToken ct)
    {
        try
        {
            return (await ReadAsync(item, url, atMs, null, ct))?.Still;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException
                                       or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            Console.Error.WriteLine($"360 lenses of {item.FileName} failed: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// The end of the file with the camera's calibration and motion, saved: Fisheye360 reads it as it would the
    /// original. Its path; null when it cannot be read. url: the gate that reads only what is asked.
    /// </summary>
    public static async Task<string?> TailAsync(MediaItem item, string url, CancellationToken ct)
    {
        if (Dir == null) return null;
        Directory.CreateDirectory(Dir);
        var tail = Path.Combine(Dir, $"{item.Id}_{item.Size}.tail");
        if (File.Exists(tail)) return tail;
        try
        {
            if (await RangeAsync(url, null, Edge, ct) is not (var end, _)) return null;
            return await SaveTailAsync(url, tail, end, Insta360Motion.TailOf(end), ct) ? tail : null;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException
                                       or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            Console.Error.WriteLine($"360 end of {item.FileName} failed: {e.Message}");
            return null;
        }
    }

    /// <summary>Both lenses at the moment (side by side, in the cache) and the end of the file, read as needed; null when they cannot be.</summary>
    private static async Task<(string Still, string Tail)?> ReadAsync(MediaItem item, string url, int atMs, IProgress<double>? progress,
        CancellationToken ct)
    {
        if (Dir == null) return null;
        Directory.CreateDirectory(Dir);
        var key = $"{item.Id}_{item.Size}";
        var tail = Path.Combine(Dir, key + ".tail");
        // The time shown is in the name: "{key}_{asked}@{shown}.jpg".
        var still = Directory.EnumerateFiles(Dir, $"{key}_{atMs}@*.jpg").FirstOrDefault();
        if (still != null && File.Exists(tail)) return (still, tail);
        progress?.Report(0.1);
        // Another moment of a video seen before: its end and its index are here already.
        byte[]? head = null;
        long indexEnd = 0;
        var tailRead = Task.FromResult(true);
        if (!File.Exists(tail) || !File.Exists(Path.Combine(Dir, key + ".index")))
        {
            var headRead = RangeAsync(url, 0, Edge, ct);
            var endRead = RangeAsync(url, null, Edge, ct);
            if (await headRead is not (var start, _) || await endRead is not (var end, var length)) return null;
            progress?.Report(0.3);
            var trailer = Insta360Motion.TailOf(end);
            (head, indexEnd) = (start, length - (trailer?.Trailer ?? 0));
            if (!File.Exists(tail)) tailRead = SaveTailAsync(url, tail, end, trailer, ct);
        }
        var stillRead = still != null ? Task.FromResult<string?>(still) : ReadStillAsync(url, key, atMs, head, indexEnd, progress, ct);
        await Task.WhenAll(tailRead, stillRead);
        if (!await tailRead || await stillRead is not { } read) return null;
        Trim();
        return (read, tail);
    }

    /// <summary>
    /// Both lenses as one picture side by side, saved in the cache; its path. From the key frames when the index can
    /// be read, else ffmpeg reads the moment from the address itself.
    /// </summary>
    private static async Task<string?> ReadStillAsync(string url, string key, int atMs, byte[]? head, long indexEnd,
        IProgress<double>? progress, CancellationToken ct)
    {
        var tmp = Path.Combine(Dir!, $"{key}_{Guid.NewGuid():N}");
        try
        {
            var shownMs = atMs;
            if (await IndexAsync(url, key, head, indexEnd, ct) is { } frames &&
                await KeyFramesAsync(url, frames, atMs / 1000.0, tmp, progress, ct) is { } seconds)
                shownMs = (int)Math.Round(seconds * 1000);
            else if (!await FFmpeg.ExtractDualStillAsync(url, atMs / 1000.0, tmp + ".jpg", LensSize, ct))
                return null;
            var still = Path.Combine(Dir!, $"{key}_{atMs}@{shownMs}.jpg");
            File.Move(tmp + ".jpg", still, true);
            return still;
        }
        finally
        {
            foreach (var part in new[] { ".0", ".1", ".jpg" })
                try { File.Delete(tmp + part); } catch (IOException) { }
        }
    }

    /// <summary>
    /// The video's index: kept from an earlier moment, or read now (head: the first bytes of the file; indexEnd:
    /// where the frames and the index end, before the camera's trailer) and kept. Null: the file is not like that.
    /// </summary>
    private static async Task<Mp4KeyFrames?> IndexAsync(string url, string key, byte[]? head, long indexEnd, CancellationToken ct)
    {
        var path = Path.Combine(Dir!, key + ".index");
        if (File.Exists(path)) return Mp4KeyFrames.Parse(await File.ReadAllBytesAsync(path, ct));
        if (head == null || Mp4KeyFrames.FindIndex(head) is not (var offset, var size)) return null;
        var count = size > 0 ? size : indexEnd - offset;
        if (count <= 8 || count > MaxIndex || await RangeAsync(url, offset, (int)count, ct) is not (var index, _)) return null;
        if (Mp4KeyFrames.Parse(index) is not { } frames) return null;
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(tmp, index, ct);
        File.Move(tmp, path, true);
        return frames;
    }

    /// <summary>The key frame of each lens nearest to the moment, decoded into target + ".jpg"; its time, null when the file is not like that.</summary>
    private static async Task<double?> KeyFramesAsync(string url, Mp4KeyFrames frames, double seconds, string target,
        IProgress<double>? progress, CancellationToken ct)
    {
        if (frames.Video.Count < 2) return null;
        progress?.Report(0.55);
        var (lens0, lens1) = (frames.Video[0], frames.Video[1]);
        if (lens0.Hevc != lens1.Hevc) return null;
        var key0 = Mp4KeyFrames.KeyNear(lens0, seconds);
        var at = Mp4KeyFrames.Seconds(lens0, key0);
        var key1 = Mp4KeyFrames.KeyNear(lens1, at);
        var read0 = RangeAsync(url, lens0.Offsets[key0], lens0.Sizes[key0], ct);
        var read1 = RangeAsync(url, lens1.Offsets[key1], lens1.Sizes[key1], ct);
        if (await read0 is not (var sample0, _) || await read1 is not (var sample1, _)) return null;
        if (sample0.Length != lens0.Sizes[key0] || sample1.Length != lens1.Sizes[key1]) return null;
        progress?.Report(0.75);
        await File.WriteAllBytesAsync(target + ".0", Mp4KeyFrames.AnnexB(lens0, sample0), ct);
        await File.WriteAllBytesAsync(target + ".1", Mp4KeyFrames.AnnexB(lens1, sample1), ct);
        var format = lens0.Hevc ? "hevc" : "h264";
        return await FFmpeg.DecodeDualStillAsync(target + ".0", target + ".1", format, target + ".jpg", LensSize, ct) ? at : null;
    }

    /// <summary>
    /// The end of the file, as much of it as the camera's records read here take (never its other records, megabytes),
    /// saved as a file of its own. end: the last bytes, read already.
    /// </summary>
    private static async Task<bool> SaveTailAsync(string url, string target, byte[] end, (long Trailer, long Needed)? trailer,
        CancellationToken ct)
    {
        var size = (int)Math.Clamp((trailer?.Needed ?? 0) + 1024, CalibrationTail, MaxTail);
        var bytes = size <= end.Length ? end[^size..] : (await RangeAsync(url, null, size, ct))?.Bytes;
        if (bytes == null) return false;
        var tmp = target + "." + Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, target, true);
        return true;
    }

    /// <summary>
    /// count bytes from that place (null: the last count bytes) and the length of the whole file; null when the
    /// address cannot give only those (never the whole file).
    /// </summary>
    private static async Task<(byte[] Bytes, long Length)?> RangeAsync(string url, long? from, int count, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = from is { } start ? new RangeHeaderValue(start, start + count - 1) : new RangeHeaderValue(null, count);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.Length is not { } length) return null;
        return (await response.Content.ReadAsByteArrayAsync(ct), length);
    }

    /// <summary>Over the limit: the least recently made go first.</summary>
    private static void Trim()
    {
        if (Dir == null) return;
        var files = new DirectoryInfo(Dir).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        long total = 0;
        foreach (var f in files)
        {
            total += f.Length;
            if (total <= CacheLimit) continue;
            try { f.Delete(); } catch (IOException) { }
        }
    }
}
