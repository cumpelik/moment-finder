using MomentFinder.Cloud;

namespace MomentFinder.Library;

/// <summary>
/// A copy of an original saved to a folder of this computer (Download in the app, a bucket copied out). One in the
/// cloud is downloaded first; the copy keeps the time of the original.
/// </summary>
public static class SaveCopy
{
    /// <summary>
    /// The item's bytes into target (replaced when it is there). Written beside it as .part first, so a break leaves
    /// no half file under the real name. Waited: somebody waits for it, the background downloads do not go first.
    /// </summary>
    public static async Task SaveAsync(MediaItem item, string target, IProgress<Rclone.CopyProgress>? progress, CancellationToken ct,
        bool waited = false)
    {
        // The download says how far; a file already here says it while it is copied (a big video takes a while).
        var here = MediaFiles.IsHere(item);
        var source = await MediaFiles.LocalPathAsync(item, ct, waited, progress).ConfigureAwait(false);
        await CopyAsync(source, target, ct, here ? progress : null).ConfigureAwait(false);
        File.SetLastWriteTimeUtc(target, DateTimeOffset.FromUnixTimeMilliseconds(item.Mtime).UtcDateTime);
    }

    /// <summary>A name in dir nothing has yet: name, then "name (2)", "name (3)"...</summary>
    public static string FreeName(string dir, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var candidate = Path.Combine(dir, name);
        for (var n = 2; File.Exists(candidate) || File.Exists(candidate + ".part"); n++)
            candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
        return candidate;
    }

    private static async Task CopyAsync(string source, string target, CancellationToken ct, IProgress<Rclone.CopyProgress>? progress)
    {
        var tmp = target + ".part";
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, true))
            await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
            {
                var buffer = new byte[1 << 20];
                var total = input.Length;
                long done = 0;
                var said = DateTime.UtcNow;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (progress != null && DateTime.UtcNow - said > TimeSpan.FromMilliseconds(500))
                    {
                        said = DateTime.UtcNow;
                        progress.Report(new Rclone.CopyProgress(done, total, total > 0 ? (int)(100 * done / total) : 0, ""));
                    }
                }
            }
            File.Move(tmp, target, true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
