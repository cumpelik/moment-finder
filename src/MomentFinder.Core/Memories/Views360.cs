using System.Security.Cryptography;
using System.Text;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Media;
using MomentFinder.People;

namespace MomentFinder.Memories;

/// <summary>
/// The views of 360 videos that follow people (Cut360 along Follow360), made once and kept: the show plays them as
/// ordinary videos, a video made of the same shots takes them as they are. A view asked for twice at the same time
/// (the show and a video being made) is made once.
/// </summary>
public sealed class Views360(PeopleRepository people, string cacheDir)
{
    /// <summary>Changed when the look of the views changes: views made before are made again.</summary>
    private const string Look = "5";
    /// <summary>The views kept: the least recently used go when there are more.</summary>
    private const long CacheLimit = 6L << 30;

    /// <summary>
    /// A 360 video in the cloud smaller than this is downloaded whole: reading a shot of it by parts took about as
    /// much (a 6 s shot of a 152 MB video: 183 MB with the probing, the seam pictures and the reading ahead).
    /// </summary>
    public long WholeBelow { get; init; } = 400L << 20;

    /// <summary>The cloud gates: the original of a 360 video in the cloud is read from them as it is cut.</summary>
    public CloudStreams? Streams { get; init; }

    private readonly Dictionary<string, Task<string>> _making = [];
    private readonly Dictionary<string, double> _progress = [];

    /// <summary>Where the view of a shot is (made or not).</summary>
    public string PathOf(MediaItem item, MovieShot shot)
    {
        var frames = MovieRenderer.FramesOf(shot.EndMs - shot.StartMs);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{Look}|{item.Id}:{item.Size}:{item.Mtime}:{shot.StartMs}:{frames}:{shot.Track}:{string.Join(',', shot.PersonIds ?? [])}")), 0, 6).ToLowerInvariant();
        return Path.Combine(cacheDir, $"{item.Id}_{shot.StartMs}_{key}.mp4");
    }

    /// <summary>The view if it is made already.</summary>
    public string? Ready(MediaItem item, MovieShot shot)
    {
        var path = PathOf(item, shot);
        if (!File.Exists(path)) return null;
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch (IOException) { }
        return path;
    }

    /// <summary>How far the view of a shot is being made (0..1); null when it is not being made now.</summary>
    public double? Progress(MediaItem item, MovieShot shot)
    {
        lock (_making) return _progress.TryGetValue(PathOf(item, shot), out var p) ? p : null;
    }

    /// <summary>Who a view follows, by name.</summary>
    public string Who(MovieShot shot)
    {
        var names = shot.PersonIds is { Count: > 0 } ids
            ? people.ListPersons(includeHidden: true).Where(p => ids.Contains(p.Id)).Select(p => p.Name).ToList()
            : [];
        return names.Count > 0 ? string.Join(" and ", names) : shot.Track != null ? "somebody" : "the way ahead";
    }

    /// <summary>
    /// The view of a shot, made when it is not there yet: read from the original (sharpest) when it is on this
    /// computer, else from the original in the cloud (a small one downloaded whole, of a big one only the shot's
    /// part: 140 MB for 8 s of a 1.9 GB video), else from its playing copy. said tells what is done. Throws
    /// MovieException when it cannot be made.
    /// </summary>
    public Task<string> GetAsync(MediaItem item, MovieShot shot, Action<string>? said, CancellationToken ct)
    {
        var path = PathOf(item, shot);
        lock (_making)
        {
            if (File.Exists(path)) return Task.FromResult(path);
            if (_making.TryGetValue(path, out var running)) return running;
            var task = Task.Run(async () =>
            {
                try
                {
                    await MakeAsync(item, shot, path, said, ct);
                    return path;
                }
                finally
                {
                    lock (_making)
                    {
                        _making.Remove(path);
                        _progress.Remove(path);
                    }
                }
            }, CancellationToken.None);
            _making[path] = task;
            _progress[path] = 0;
            return task;
        }
    }

    private async Task MakeAsync(MediaItem item, MovieShot shot, string path, Action<string>? said, CancellationToken ct)
    {
        Cut360.Source? source = null;
        var original = await Task.Run(() => MediaFiles.LocalNow(item), ct);
        if (original != null && File.Exists(original)) source = await Cut360.OriginalAsync(original, ct);
        else if (item.Remote != null && item.Size < WholeBelow && await DownloadAsync(item, said, ct) is { } downloaded)
            source = await Cut360.OriginalAsync(downloaded, ct);
        else if (item.Remote != null && await FromCloudAsync(item, said, ct) is { } cloud) source = cloud;
        else if (Proxy360.Ready(item) is { } copy) source = await Cut360.CopyAsync(copy, ct);
        else if (item.Remote != null) throw new MovieException("the 360 video could not be read from the cloud");
        if (source == null) throw new MovieException("the 360 video does not open");
        Directory.CreateDirectory(cacheDir);
        var name = Who(shot);
        var frames = MovieRenderer.FramesOf(shot.EndMs - shot.StartMs);
        var (ok, errors) = await Cut360.RenderAsync(source, shot.StartMs / 1000.0, Cameras(item, shot, frames), path,
            new Said<double>(p =>
            {
                lock (_making) _progress[path] = p;
                said?.Invoke($"Following {name} in the 360 video {item.FileName}: {p * 100:0} %");
            }), ct);
        if (!ok)
        {
            var line = errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
            throw new MovieException("its view could not be made: " + (line.Length > 300 ? line[..300] : line));
        }
        Trim();
    }

    /// <summary>The original downloaded whole (kept in the cache of downloaded files); null when the cloud cannot be reached.</summary>
    private static async Task<string?> DownloadAsync(MediaItem item, Action<string>? said, CancellationToken ct)
    {
        try
        {
            return await MediaFiles.LocalPathAsync(item, ct, progress: new Said<Rclone.CopyProgress>(p =>
                said?.Invoke($"Downloading the 360 video {item.FileName}: {p.Text}")));
        }
        catch (Exception e) when (e is RcloneException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The original in the cloud as a source, read as it is cut: first its end (the camera's motion and calibration)
    /// and, the first time its camera is seen in this run, a few of its pictures for where the lenses meet (SeamFit).
    /// Null when the cloud cannot be reached.
    /// </summary>
    private async Task<Cut360.Source?> FromCloudAsync(MediaItem item, Action<string>? said, CancellationToken ct)
    {
        if (Streams == null) return null;
        said?.Invoke($"Reading the 360 video {item.FileName} from the cloud");
        // Small reads far apart (the end, key frames) from the gate that reads only what is asked, the shot from one for cuts.
        if (await Streams.UrlAsync(item, ct, GateUse.Pieces) is not { } pieces || await Still360.TailAsync(item, pieces, ct) is not { } tail)
            return null;
        var ms = item.DurationMs ?? 0;
        var model = await SeamFit.FitAsync(tail, (share, token) => Still360.LensesAsync(item, pieces, (int)(share * ms), token), ct);
        return await Streams.UrlAsync(item, ct, GateUse.Cut) is { } url ? await Cut360.CloudAsync(url, tail, model, ct) : null;
    }

    /// <summary>
    /// Where the view looks in each picture of a 360 shot: after the shot's person (their track; another track of
    /// theirs when the analysis was made again), with the other named people near them in the picture too. The one
    /// holding the camera is followed by their figure (InterestingMoments.HolderOf), not by one of their tracks,
    /// and does not pull a view of somebody else to themself.
    /// </summary>
    private List<Camera> Cameras(MediaItem item, MovieShot shot, int frames)
    {
        var named = people.NamedTracks(item.Id);
        var all = people.TrackPaths(item.Id);
        var holder = InterestingMoments.HolderOf(all.Select(Box), people.FacedTracks(item.Id));
        var figure = holder.Figure.Select(b => new TrackBox(b.Track, (int)b.TimeMs, (float)b.X, (float)b.Y, (float)b.W, (float)b.H)).ToList();
        bool Near(IEnumerable<TrackBox> boxes) => boxes.Any(b => b.TimeMs >= shot.StartMs - 2000 && b.TimeMs <= shot.EndMs + 2000);
        // The followed track (also of somebody without a name), and the named people who may come near; not what
        // the analysis found of the holder besides their figure (a glove, the jacket: it lies in the figure).
        var paths = all.Where(b => !holder.Tracks.Contains(b.Track) && (named.ContainsKey(b.Track) || b.Track == shot.Track)).GroupBy(b => b.Track)
            .Where(g => Near(g) && (g.Key == shot.Track || !PartOf(g, figure)))
            .ToDictionary(g => g.Key, g => g.ToList());
        var order = paths.Keys.ToList();
        var lead = shot.Track is { } track && paths.ContainsKey(track) ? order.IndexOf(track)
            : order.FindIndex(t => named.TryGetValue(t, out var who) && shot.PersonIds?.Contains(who) == true);
        var followed = order.Select(t => new Follow360.PersonPath(paths[t])).ToList();
        if (shot.Track is { } theirs && holder.Tracks.Contains(theirs) && Near(figure))
        {
            followed.Add(new Follow360.PersonPath(figure));
            lead = followed.Count - 1;
        }
        var interval = PeopleAnalyzer.FrameIntervalMs(item.DurationMs ?? 0);
        return Follow360.Path(followed, shot.StartMs, frames, MovieRenderer.Fps, interval, lead);

        static InterestingMoments.Box360 Box(TrackBox b) => new(b.Track, b.TimeMs, b.X, b.Y, b.W, b.H);
    }

    /// <summary>A track that lies in the holder's figure at half of the moments both are seen, or more.</summary>
    private static bool PartOf(IEnumerable<TrackBox> boxes, List<TrackBox> figure)
    {
        var at = new Dictionary<int, TrackBox>();
        foreach (var f in figure) at.TryAdd(f.TimeMs, f);
        int both = 0, inside = 0;
        foreach (var b in boxes)
        {
            if (!at.TryGetValue(b.TimeMs, out var o)) continue;
            both++;
            if (InterestingMoments.Inside(new(b.Track, b.TimeMs, b.X, b.Y, b.W, b.H), new(o.Track, o.TimeMs, o.X, o.Y, o.W, o.H)) >= 0.8) inside++;
        }
        return both > 0 && 2 * inside >= both;
    }

    private void Trim()
    {
        try
        {
            long total = 0;
            foreach (var f in new DirectoryInfo(cacheDir).GetFiles("*.mp4").OrderByDescending(f => f.LastAccessTimeUtc))
            {
                total += f.Length;
                if (total > CacheLimit) f.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Trimmed the next time.
        }
    }

    /// <summary>Progress said on the thread that reports it.</summary>
    private sealed class Said<T>(Action<T> say) : IProgress<T>
    {
        public void Report(T value) => say(value);
    }
}
