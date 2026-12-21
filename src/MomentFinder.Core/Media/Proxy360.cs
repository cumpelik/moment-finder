using MomentFinder.Library;

namespace MomentFinder.Media;

/// <summary>
/// The playing copies of 360 videos (see FFmpeg.Make360ProxyAsync): made in the background after the analysis, or
/// right away when a video is opened first; kept up to a size limit, the least recently played go first. A copy being
/// made shows its progress and can be stopped.
/// </summary>
public static class Proxy360
{
    private const long CacheLimit = 20L << 30;

    private sealed class Job
    {
        public required Task<string?> Task;
        public required CancellationTokenSource Cancel;
        public double Progress;
        public DateTime Started = DateTime.UtcNow;
    }

    private static readonly Dictionary<string, Job> Running = [];

    public static string? Dir { get; set; }

    /// <summary>
    /// The videos of folders prepared for watching (Library.PreparedFolders): their copies stay beyond the limit, and
    /// go only when the disk runs short of space.
    /// </summary>
    public static Func<IReadOnlySet<long>>? KeptIds { get; set; }

    /// <summary>Space left free on the disk: below it the copies of prepared folders go too.</summary>
    private const long KeepFree = 5L << 30;

    /// <summary>The video of a copy, from its name ("{id}_{size}_{time}_e2.mp4").</summary>
    private static long IdOf(FileInfo f) => long.TryParse(f.Name.Split('_')[0], out var id) ? id : 0;

    private static bool Kept(FileInfo f, IReadOnlySet<long> kept) => kept.Contains(IdOf(f));

    private static string? PathOf(MediaItem item)
    {
        if (Dir == null || !File.Exists(item.FullPath)) return null;
        var info = new FileInfo(item.FullPath);
        return Path.Combine(Dir, $"{item.Id}_{info.Length}_{info.LastWriteTimeUtc.Ticks}_e2.mp4");
    }

    /// <summary>
    /// The copy if it is there already. Also when the original is not on this computer now (a video of a cloud folder
    /// let go from the cache after its copy was made): found by the item and its size.
    /// </summary>
    public static string? Ready(MediaItem item)
    {
        var path = PathOf(item) is { } exact && File.Exists(exact) ? exact : Made(item);
        if (path == null) return null;
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { }
        return path;
    }

    /// <summary>A copy made of this item earlier, whatever the time of its original then (a fetched file gets a new one when it is used).</summary>
    private static string? Made(MediaItem item)
    {
        try
        {
            return Dir != null && Directory.Exists(Dir)
                ? Directory.EnumerateFiles(Dir, $"{item.Id}_{item.Size}_*_e2.mp4").FirstOrDefault()
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A copy started or ended (made, stopped, failed): what the thumbnails say about it may have changed.</summary>
    public static event Action? Changed;

    /// <summary>The copy is there (nothing is touched).</summary>
    public static bool Has(MediaItem item) => PathOf(item) is { } exact && File.Exists(exact) || Made(item) != null;

    /// <summary>For the thumbnail's badge: null no copy yet, false being made now, true ready to play smoothly.</summary>
    public static bool? State(MediaItem item)
    {
        if (PathOf(item) is not { } path) return Made(item) != null ? true : null;
        if (File.Exists(path) || Made(item) != null) return true;
        lock (Running) return Running.ContainsKey(path) ? false : null;
    }

    public static bool HasRoom
    {
        get
        {
            if (Dir == null || !Directory.Exists(Dir)) return true;
            var kept = KeptIds?.Invoke() ?? new HashSet<long>();
            return new DirectoryInfo(Dir).GetFiles("*.mp4").Where(f => !Kept(f, kept)).Sum(f => f.Length) < CacheLimit * 9 / 10;
        }
    }

    /// <summary>How far the copy of this item is (0..1) and the time left, while it is being made.</summary>
    public static (double Done, TimeSpan? Left)? Progress(MediaItem item)
    {
        if (PathOf(item) is not { } target) return null;
        lock (Running)
        {
            if (!Running.TryGetValue(target, out var job)) return null;
            var elapsed = DateTime.UtcNow - job.Started;
            TimeSpan? left = job.Progress > 0.02 && elapsed.TotalSeconds > 3
                ? TimeSpan.FromSeconds(elapsed.TotalSeconds * (1 - job.Progress) / job.Progress) : null;
            return (job.Progress, left);
        }
    }

    /// <summary>Stops making this copy (the user does not want to wait, or the background work is paused).</summary>
    public static void Stop(MediaItem item)
    {
        if (PathOf(item) is not { } target) return;
        lock (Running)
            if (Running.TryGetValue(target, out var job)) job.Cancel.Cancel();
    }

    /// <summary>The copy, made if needed; null when it cannot be made or was stopped.</summary>
    public static Task<string?> GetAsync(MediaItem item, CancellationToken ct = default)
    {
        if (PathOf(item) is not { } target) return Task.FromResult<string?>(null);
        lock (Running)
        {
            if (File.Exists(target)) return Task.FromResult(Ready(item));
            if (Running.TryGetValue(target, out var running))
            {
                ct.Register(running.Cancel.Cancel);
                return running.Task;
            }
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Job? job = null;
            var progress = new Progress<double>(p => { if (job != null) job.Progress = p; });
            var task = Task.Run(async () =>
            {
                try
                {
                    var model = await SeamFit.FitAsync(item.FullPath, cts.Token);
                    var motion = Fisheye360.MotionOf(item.FullPath);
                    var seconds = (item.DurationMs ?? 0) / 1000.0;
                    var fps = await FFmpeg.FrameRateAsync(item.FullPath, cts.Token);
                    var ok = await FFmpeg.Make360ProxyAsync(item.FullPath, target, (int)(seconds * fps), fps,
                        (frame, lenses, picture) =>
                        {
                            var at = frame / fps;
                            Fisheye360.RenderEquirect(lenses, FFmpeg.Proxy360Lens, picture, FFmpeg.Proxy360Width, FFmpeg.Proxy360Height,
                                model, motion?.LensFromLevel(at) ?? Rot3.Identity);
                        }, progress, cts.Token);
                    Trim();
                    return ok ? target : null;
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"360 copy of {item.FileName} failed: {e.Message}");
                    return null;
                }
                finally
                {
                    lock (Running) Running.Remove(target);
                    cts.Dispose();
                    Changed?.Invoke();
                }
            }, CancellationToken.None);
            job = new Job { Task = task, Cancel = cts };
            Running[target] = job;
            Changed?.Invoke();
            return task;
        }
    }

    /// <summary>Copies over the limit go (and copies of prepared folders, when the disk runs short).</summary>
    public static void Trim()
    {
        if (Dir == null || !Directory.Exists(Dir)) return;
        // Copies of an earlier kind (both lenses side by side) are not played any more.
        foreach (var old in new DirectoryInfo(Dir).GetFiles("*.mp4").Where(f => !f.Name.EndsWith("_e2.mp4", StringComparison.Ordinal)))
            try { old.Delete(); } catch (IOException) { }
        var kept = KeptIds?.Invoke() ?? new HashSet<long>();
        var all = new DirectoryInfo(Dir).GetFiles("*.mp4").OrderByDescending(f => f.LastAccessTimeUtc).ToList();
        long total = 0;
        foreach (var f in all.Where(f => !Kept(f, kept)))
        {
            total += f.Length;
            if (total <= CacheLimit) continue;
            try { f.Delete(); } catch (IOException) { }
        }
        // The disk runs short: the copies of prepared folders go too, the least recently played first.
        long free;
        try { free = new DriveInfo(Dir).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return; }
        foreach (var f in Enumerable.Reverse(all).Where(f => Kept(f, kept)))
        {
            if (free >= KeepFree) break;
            try
            {
                var length = f.Length;
                f.Delete();
                free += length;
            }
            catch (IOException) { }
        }
    }
}
