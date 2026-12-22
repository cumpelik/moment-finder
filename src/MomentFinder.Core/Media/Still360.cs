using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using MomentFinder.Library;

namespace MomentFinder.Media;

/// <summary>
/// A moment of a 360 video that lives in the cloud, without downloading the video (an Insta360 file has gigabytes):
/// both lenses at that moment read from the cloud gate, leveled with the camera's motion and its lens calibration,
/// which the camera keeps at the end of the file (only that end is read). Kept in a small cache.
/// </summary>
public static class Still360
{
    private const long CacheLimit = 2L << 30;
    private const int LensSize = 2048;

    /// <summary>The end of an Insta360 file: the calibration lies in its last 512 KB, the motion in its trailer.</summary>
    private const int CalibrationTail = 512 * 1024;
    private const int MaxTail = 64 << 20;

    public static string? Dir { get; set; }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The leveled picture of everything around (equirectangular, BGRA) at that time; null when it cannot be read.</summary>
    public static async Task<DecodedImage?> LoadAsync(MediaItem item, string url, int atMs, CancellationToken ct)
    {
        if (Dir == null) return null;
        Directory.CreateDirectory(Dir);
        var key = $"{item.Id}_{item.Size}";
        var tail = Path.Combine(Dir, key + ".tail");
        var still = Path.Combine(Dir, $"{key}_{atMs}.jpg");
        try
        {
            if (!File.Exists(tail) && !await SaveTailAsync(url, tail, ct)) return null;
            if (!File.Exists(still))
            {
                var tmp = still + ".tmp.jpg";
                if (!await FFmpeg.ExtractDualStillAsync(url, atMs / 1000.0, tmp, LensSize, ct)) return null;
                File.Move(tmp, still, true);
                Trim();
            }
            return await Task.Run(() =>
            {
                var lenses = ImageCodec.DecodeForDisplay(still, LensSize * 2, LensSize);
                if (lenses.Width != LensSize * 2 || lenses.Height != LensSize) return null;
                // The tail stands for the file: its calibration and motion are found from the end, as in the original.
                var model = Fisheye360.ModelOf(tail);
                var level = Fisheye360.LevelAt(tail, atMs / 1000.0) ?? Rot3.Identity;
                var (width, height) = (LensSize * 2, LensSize);
                var picture = new byte[width * height * 4];
                Fisheye360.RenderEquirect(lenses.Bgra, LensSize, picture, width, height, model, level);
                return new DecodedImage(picture, width, height);
            }, ct);
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException or ImageMagick.MagickException
                                       or TaskCanceledException { CancellationToken.IsCancellationRequested: false })
        {
            Console.Error.WriteLine($"360 still of {item.FileName} failed: {e.Message}");
            return null;
        }
    }

    /// <summary>The end of the file (its last bytes, as many as the camera's records take), saved as a file of its own.</summary>
    private static async Task<bool> SaveTailAsync(string url, string target, CancellationToken ct)
    {
        var foot = await LastBytesAsync(url, 78, ct);
        if (foot == null) return false;
        var size = CalibrationTail;
        if (foot.Length == 78 && System.Text.Encoding.ASCII.GetString(foot, 46, 32) == Insta360Motion.Magic)
            size = (int)Math.Clamp(BinaryPrimitives.ReadUInt32LittleEndian(foot.AsSpan(38)) + 1024L, CalibrationTail, MaxTail);
        if (await LastBytesAsync(url, size, ct) is not { } bytes) return false;
        var tmp = target + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, target, true);
        return true;
    }

    /// <summary>The last count bytes of what the address serves; null when it cannot give only those (never the whole file).</summary>
    private static async Task<byte[]?> LastBytesAsync(string url, int count, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(null, count);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.PartialContent) return null;
        return await response.Content.ReadAsByteArrayAsync(ct);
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
