using MomentFinder.Library;

namespace MomentFinder.Cloud;

/// <summary>
/// The way to the bytes of an item. A local file is just its path; a cloud item is fetched into the local
/// cache the first time it is needed (thumbnail, analysis, viewing, export) and kept while the cache has room.
/// A cloud item whose twin (the same file) is in a folder on this computer is read from there: a folder and its
/// clone in the cloud, or a folder added to a cloud folder, are not downloaded again.
/// </summary>
public static class MediaFiles
{
    private static Rclone? _rclone;
    private static string? _cacheDir;
    private static readonly SemaphoreSlim Gate = new(3);
    /// <summary>
    /// Somebody waits for these (the viewer, Download): they do not queue behind the background work. Six: photos
    /// come three times faster six at once than one by one (a second of asking before each file's bytes come).
    /// </summary>
    private static readonly SemaphoreSlim WaitedGate = new(6);
    /// <summary>Files being fetched now: a second request for one waits for the same download.</summary>
    private static readonly Dictionary<string, Task> Fetching = [];

    private static Func<MediaItem, string?>? _localTwin;

    public static void Configure(Rclone rclone, string cacheDir, Func<MediaItem, string?>? localTwin = null)
    {
        _rclone = rclone;
        _cacheDir = cacheDir;
        _localTwin = localTwin;
    }

    /// <summary>
    /// Gigabytes the cloud cache may use; the least recently used files go first. Unset: half of what the disk could
    /// give it (its free space and the cache itself, less what stays free), at least MinCacheGb. A fixed 10 GB was
    /// less than the originals of one trip with a 360 camera, so every video made of them downloaded them again.
    /// </summary>
    public static double? CacheLimitGb { get; set; }

    private const double MinCacheGb = 10;
    private const long Gigabyte = 1L << 30;

    public static bool IsLocal(MediaItem item) => item.Remote == null || IsCached(item);

    /// <summary>The bytes are on this computer (fetched, or a twin in a local folder); nothing is touched or downloaded.</summary>
    public static bool IsHere(MediaItem item) => IsLocal(item) || _localTwin?.Invoke(item) != null;

    /// <summary>
    /// Files of folders prepared for watching (Library.PreparedFolders): they stay beyond the cache's limit, and go
    /// only when the disk runs short of space.
    /// </summary>
    public static Func<IReadOnlySet<string>>? KeptFiles { get; set; }

    private static bool IsCached(MediaItem item) =>
        new FileInfo(item.FullPath) is { Exists: true } fi && fi.Length == item.Size;

    /// <summary>
    /// Where the item's bytes are on this computer right now: its own file, the copy fetched from the cloud, or its
    /// twin in a local folder. Null when they would have to be downloaded (nothing is downloaded here).
    /// </summary>
    public static string? LocalNow(MediaItem item)
    {
        if (item.Remote == null) return item.FullPath;
        if (IsCached(item))
        {
            // Touch: the cache trims by last use.
            try { File.SetLastWriteTimeUtc(item.FullPath, DateTime.UtcNow); } catch (IOException) { }
            return item.FullPath;
        }
        return _localTwin?.Invoke(item);
    }

    /// <summary>
    /// The local path of the item's bytes, downloaded first when needed. Waited: somebody is looking at the screen
    /// for it (the viewer), so it does not wait for the downloads of the background analysis.
    /// </summary>
    public static async Task<string> LocalPathAsync(MediaItem item, CancellationToken ct, bool waited = false,
        IProgress<Rclone.CopyProgress>? progress = null, bool hurry = false)
    {
        if (LocalNow(item) is { } here) return here;
        if (_rclone == null) throw new InvalidOperationException("Cloud access is not configured");
        var gate = waited ? WaitedGate : Gate;
        await gate.WaitAsync(ct);
        try
        {
            var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            while (true)
            {
                Task? running;
                lock (Fetching)
                    if (!Fetching.TryAdd(item.FullPath, mine.Task)) running = Fetching[item.FullPath];
                    else running = null;
                if (running == null) break;
                // Already on its way (the analysis fetches it): that download, not a second one into the same file.
                await running.WaitAsync(ct);
                if (IsCached(item)) return item.FullPath;
            }
            try
            {
                if (!IsCached(item))
                {
                    MakeRoom(item, waited);
                    // Somebody waits: several connections at once. The background keeps to one each, so it does
                    // not take the line from the viewer.
                    try
                    {
                        // Prepared for watching (hurry): a few connections, the user waits for it in the evening.
                        await _rclone.DownloadAsync(item.Remote!, item.FullPath, progress, ct, waited ? 24 : hurry ? 4 : 1);
                    }
                    catch (RcloneException e) when (e.Message.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase) ||
                                                    e.Message.Contains("no space left on device", StringComparison.OrdinalIgnoreCase))
                    {
                        throw NoRoom(item, FreeSpace());
                    }
                    // rclone gives the file its time in the cloud (2017 for a video of 2017): the cache trims by
                    // last use, and would take the file just fetched first, before it was looked at.
                    try { File.SetLastWriteTimeUtc(item.FullPath, DateTime.UtcNow); } catch (IOException) { }
                    Fetched?.Invoke(item.Id);
                }
            }
            finally
            {
                lock (Fetching) Fetching.Remove(item.FullPath);
                mine.SetResult();
            }
        }
        finally
        {
            gate.Release();
        }
        return item.FullPath;
    }

    /// <summary>An item of a cloud source is on this computer now (its thumbnail says so); raised on a background thread.</summary>
    public static event Action<long>? Fetched;

    /// <summary>Space left free on the disk of the cache, so the computer and its other programs go on working.</summary>
    private const long KeepFree = 5L << 30;

    private static readonly Lock Trimming = new();

    /// <summary>Deletes the least recently used cached cloud files above the limit.</summary>
    public static void TrimCache() => Trim(0, release: true);

    /// <summary>
    /// Room for an item about to be fetched. Trimming only when the analysis had nothing left to do was not enough:
    /// a night of reading a cloud folder of videos filled the disk, and every next download failed half written.
    /// </summary>
    private static void MakeRoom(MediaItem item, bool waited)
    {
        // Only somebody waiting for it takes the place of a prepared folder: the background waits instead (prepared
        // folders would push each other out).
        var free = Trim(Math.Max(0, item.Size), release: waited);
        // The viewer still gets its one file; the background stops with a clear reason instead of a full disk.
        if (!waited && free < Math.Max(0, item.Size) + KeepFree)
            throw NoRoom(item, free);
    }

    private static NoRoomException NoRoom(MediaItem item, long free) =>
        new($"Not enough free disk space to fetch {item.RelPath} from the cloud ({Rclone.SizeText(Math.Max(0, free))} free). " +
            "Free some space on the disk; the analysis goes on then.");

    /// <summary>
    /// Deletes the least recently used files until the cache and the disk have room for need bytes; the disk's free
    /// bytes then. The files of prepared folders do not count to the cache's limit; when the disk is still short they
    /// go too (release), the least recently used first.
    /// </summary>
    private static long Trim(long need, bool release)
    {
        if (_cacheDir == null || !Directory.Exists(_cacheDir)) return long.MaxValue;
        lock (Trimming)
        {
            string[] busy;
            lock (Fetching) busy = [.. Fetching.Keys];
            var kept = KeptFiles?.Invoke() ?? new HashSet<string>();
            var all = new DirectoryInfo(_cacheDir).EnumerateFiles("*", SearchOption.AllDirectories)
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            var files = all.Where(f => !kept.Contains(f.FullName)).ToList();
            var total = files.Sum(f => f.Length);
            var free = FreeSpace();
            var least = (long)(MinCacheGb * Gigabyte);
            var limit = CacheLimitGb is { } gb ? (long)(gb * Gigabyte)
                : free == long.MaxValue ? least : Math.Max(least, (total + free - KeepFree) / 2);
            foreach (var f in files)
            {
                // A part file (rclone's, or the download's before it gets its name): being written for a download
                // now, or left by one that failed (the disk was full).
                var partial = f.Name.EndsWith(".partial", StringComparison.Ordinal) || f.Name.EndsWith(".part", StringComparison.Ordinal);
                if (partial && busy.Any(b => f.FullName.StartsWith(b + ".", StringComparison.OrdinalIgnoreCase))) continue;
                if (!partial && total + need <= limit && free - need >= KeepFree) continue;
                if (!partial && busy.Contains(f.FullName, StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    var length = f.Length;
                    f.Delete();
                    total -= length;
                    if (free != long.MaxValue) free += length;
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            if (!release || free == long.MaxValue) return free;
            foreach (var f in all.Where(f => kept.Contains(f.FullName)))
            {
                if (free - need >= KeepFree) break;
                if (busy.Contains(f.FullName, StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    var length = f.Length;
                    f.Delete();
                    free += length;
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return free;
        }
    }

    private static long FreeSpace()
    {
        try { return new DriveInfo(_cacheDir!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return long.MaxValue; }
    }
}

/// <summary>
/// A cloud file could not be fetched because the disk is full. Not the file's fault: whoever wanted it stops and tries
/// later, instead of putting the item down as unreadable.
/// </summary>
public sealed class NoRoomException(string message) : IOException(message);
