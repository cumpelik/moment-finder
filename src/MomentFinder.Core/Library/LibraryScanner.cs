using System.Collections.Concurrent;
using MomentFinder.Media;

namespace MomentFinder.Library;

/// <summary>Moved: files found again under another path or in another source; they keep everything known about them.</summary>
public sealed record ScanResult(int Added, int Changed, int Missing, int Total, int Moved = 0);

/// <summary>Walks a source and brings the index up to date. Only new and changed files are read.</summary>
public sealed class LibraryScanner
{
    private readonly MediaRepository _repo;
    private readonly Cloud.Rclone? _rclone;

    /// <summary>
    /// A batch of new files of a folder in the cloud was read into the library (a long first reading goes by batches):
    /// in a shared library the other computers are told now, not when the whole folder is done, so they do not fetch
    /// the same files to read them too.
    /// </summary>
    public Action<Source>? BatchRead { get; set; }

    /// <summary>
    /// The address a video of a folder in the cloud can be read from in parts (null: it cannot, it is downloaded
    /// then); set by the indexer.
    /// </summary>
    public Func<MediaItem, CancellationToken, Task<string?>>? VideoStream { get; set; }

    public LibraryScanner(MediaRepository repo, Cloud.Rclone? rclone = null)
    {
        _repo = repo;
        _rclone = rclone;
    }

    public async Task<ScanResult> ScanAsync(Source source, IProgress<string>? progress, CancellationToken ct)
    {
        if (source.Kind == SourceKinds.Cloud)
            return await ScanCloudAsync(source, progress, ct);
        if (source.Kind != SourceKinds.Local)
            throw new NotSupportedException($"Source kind {source.Kind} is not supported"); 
        if (!Directory.Exists(source.Root))
            throw new DirectoryNotFoundException(source.Root);

        var known = _repo.KnownFiles(source.Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var todo = new List<(string Full, string Rel, MediaKind Kind, FileInfo Info, bool IsNew)>();

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        foreach (var full in Directory.EnumerateFiles(source.Root, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (FileTypes.KindOf(full) is not { } kind) continue;
            var rel = Path.GetRelativePath(source.Root, full).Replace(Path.DirectorySeparatorChar, '/');
            if (IsIgnored(rel)) continue;
            seen.Add(rel);
            var info = new FileInfo(full);
            var mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            if (known.TryGetValue(rel, out var k) && k.Size == info.Length && k.Mtime == mtime && !k.IsMissing)
                continue;
            todo.Add((full, rel, kind, info, !known.ContainsKey(rel)));
        }

        // Files that came back unchanged (a reconnected disk) only lose the missing flag.
        var returned = todo.Where(t => known.TryGetValue(t.Rel, out var k) && k.IsMissing && k.Size == t.Info.Length &&
                                       k.Mtime == new DateTimeOffset(t.Info.LastWriteTimeUtc).ToUnixTimeMilliseconds())
            .ToList();
        _repo.SetMissing(returned.Select(t => known[t.Rel].Id), false);
        todo = todo.Except(returned).ToList();

        var scanned = new ConcurrentBag<ScannedFile>();
        var newPaths = todo.Where(t => t.IsNew).Select(t => t.Rel).ToHashSet(StringComparer.Ordinal);
        var movedIds = new HashSet<long>();
        var done = 0;
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (t, token) =>
            {
                try
                {
                    scanned.Add(await MediaProbe.ProbeAsync(t.Full, t.Rel, t.Kind, t.Info, token));
                }
                catch (IOException)
                {
                    // Locked or vanished meanwhile; the next scan tries again.
                }
                catch (UnauthorizedAccessException)
                {
                }
                var n = Interlocked.Increment(ref done);
                if (n % 50 == 0) progress?.Report($"Reading the new photos and videos of {source.Name}: {n}/{todo.Count}");
                // Save in batches, so a large first scan shows up in the grid while it runs.
                if (scanned.Count >= 200)
                    Flush();
            });
        Flush();

        var missing = known.Values.Where(k => !k.IsMissing && !seen.Contains(k.RelPath) && !movedIds.Contains(k.Id)).Select(k => k.Id).ToList();
        _repo.SetMissing(missing, true);
        _repo.SetLastScan(source.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var added = todo.Count(t => t.IsNew) - movedIds.Count;
        return new ScanResult(added, todo.Count(t => !t.IsNew), missing.Count, seen.Count, movedIds.Count);

        void Flush()
        {
            var batch = new List<ScannedFile>();
            while (scanned.TryTake(out var f)) batch.Add(f);
            lock (_repo)
            {
                // A file under a path not seen before may be a known one that was moved: the same content, and the
                // old place is gone. Its row moves along, with the thumbnail, the people, the buckets, everything.
                var fresh = new List<ScannedFile>();
                foreach (var f in batch)
                {
                    if (newPaths.Contains(f.RelPath) && MovedFrom(source, f, movedIds, seen) is { } old)
                    {
                        _repo.Move(old, source.Id, f.RelPath, f.Mtime);
                        movedIds.Add(old);
                    }
                    else fresh.Add(f);
                }
                _repo.Upsert(source.Id, fresh);
            }
        }
    }

    /// <summary>
    /// The row of the same file at its earlier place, when that place is empty now: marked missing, or (another
    /// source not scanned yet) no file there any more, or in this source a path this scan did not meet (also a
    /// rename that only changes the case of letters). A file still at its old place makes this one a copy.
    /// </summary>
    private long? MovedFrom(Source source, ScannedFile file, HashSet<long> taken, HashSet<string>? seen)
    {
        if (file.QuickHash == null) return null;
        var same = _repo.SameContent(file.QuickHash, file.Size).Where(c => !taken.Contains(c.Id)).ToList();
        var gone = same.FirstOrDefault(c => c.Missing)
                   ?? same.FirstOrDefault(c => c.SourceId == source.Id && seen != null && !seen.Contains(c.RelPath))
                   ?? same.FirstOrDefault(c => c.SourceId != source.Id && c.Kind == SourceKinds.Local && Directory.Exists(c.Root) &&
                                               !File.Exists(Path.Combine(c.Root, c.RelPath.Replace('/', Path.DirectorySeparatorChar))));
        return gone?.Id;
    }

    /// <summary>
    /// A cloud source: the listing says what changed, and the new files are in the library at once, known by their
    /// names (Listed). Then they are read in batches: photos are fetched into the cache (rclone transfers several at
    /// once) and read like local files, videos are read from where they are when they can be (VideoStream). The
    /// cache is trimmed later.
    /// </summary>
    private async Task<ScanResult> ScanCloudAsync(Source source, IProgress<string>? progress, CancellationToken ct)
    {
        if (_rclone == null || source.Remote == null) throw new InvalidOperationException("Cloud access is not configured");
        progress?.Report($"Looking for new photos and videos in {source.Name} in the cloud");
        // Names and sizes are enough to see what is new: the listing that also asks every file for its own time takes
        // minutes for a folder of thousands of photos, at every start of every computer.
        var remote = await _rclone.ListAsync(source.Remote, ct, uploadTimes: true);
        // Whose the folder is: the backup of another computer's folder is only for looking here.
        if (await Cloud.FolderMarker.ReadAsync(_rclone, source.Remote, ct) is { } marker)
            _repo.SetCloudRole(source.Id, marker.IsBackup, marker.IsBackup ? marker.HomeName : null);
        var known = _repo.KnownFiles(source.Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var todo = new List<Cloud.RemoteFile>();
        foreach (var f in remote)
        {
            if (FileTypes.KindOf(f.Path) == null || IsIgnored(f.Path)) continue;
            seen.Add(f.Path);
            // The same place and size (also when uploaded again): not worth fetching and analyzing again.
            if (known.TryGetValue(f.Path, out var k) && k.Size == f.Size && !k.IsMissing && !k.IsListed) continue;
            todo.Add(f);
        }
        var movedIds = new HashSet<long>();
        bool IsNew(string relPath) => !known.TryGetValue(relPath, out var k) || k.IsListed;

        // A first reading takes long (every photo fetched, every video looked into): the folders and the files are
        // in the library at once, dated by their paths, and what is read fills in.
        _repo.AddListed(source.Id, todo.Where(f => !known.ContainsKey(f.Path)).Select(f => Listed(f)).ToList());

        var done = 0;
        progress?.Report($"Reading the new photos and videos of {source.Name}: 0/{todo.Count}");
        // Small batches: each batch shows in the library at once.
        foreach (var all in todo.Chunk(20))
        {
            // Another computer of the library may be reading the same folder now: what it read meanwhile is known
            // here already and is not fetched a second time.
            var now = _repo.KnownFiles(source.Id);
            var chunk = all.Where(f => !(now.TryGetValue(f.Path, out var k) && k.Size == f.Size && !k.IsMissing && !k.IsListed)).ToArray();
            done += all.Length - chunk.Length;
            if (chunk.Length == 0) continue;
            var scanned = new ConcurrentBag<ScannedFile>();
            // A video is read from where it is: its start and end and what ffprobe asks for, not the whole video (a
            // second or two against minutes). A few at once: most of the time goes to waiting for the storage.
            if (VideoStream != null)
            {
                var videos = chunk.Where(f => FileTypes.KindOf(f.Path) == MediaKind.Video && !File.Exists(LocalOf(source, f))).ToList();
                await Parallel.ForEachAsync(videos, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (f, token) =>
                {
                    var item = new MediaItem
                    {
                        SourceId = source.Id, RelPath = f.Path, Kind = MediaKind.Video, Size = f.Size, SourceRoot = source.Root, SourceRemote = source.Remote,
                    };
                    if (await VideoStream(item, token) is { } url && await MediaProbe.ProbeVideoAtAsync(url, f.Path, f.Size, f.ModTime, token) is { } probed)
                        scanned.Add(probed);
                });
            }
            var streamed = scanned.Select(f => f.RelPath).ToHashSet(StringComparer.Ordinal);
            var fetch = chunk.Where(f => !streamed.Contains(f.Path)).ToList();
            if (fetch.Count > 0)
            {
                var list = Path.Combine(source.Root, ".files-" + Guid.NewGuid().ToString("N") + ".txt");
                Directory.CreateDirectory(source.Root);
                await File.WriteAllLinesAsync(list, fetch.Select(f => f.Path), ct);
                try
                {
                    await _rclone.RunAsync(["copy", source.Remote, source.Root, "--files-from-raw", list, "--transfers", "6"], ct);
                }
                finally
                {
                    File.Delete(list);
                }
            }
            foreach (var f in fetch)
            {
                var local = LocalOf(source, f);
                if (!File.Exists(local)) continue;
                var info = new FileInfo(local);
                try
                {
                    var probed = await MediaProbe.ProbeAsync(local, f.Path, FileTypes.KindOf(f.Path)!.Value, info, ct);
                    // The cloud's size decides what changed next time, not the cached copy's. The time is the file's
                    // own: the fetched copy has it (the listing only said when the file came to the storage).
                    scanned.Add(probed with { Size = f.Size, Mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() });
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Not readable now: the others of the batch are read, this one at the next scan.
                }
            }
            // Moved inside the cloud or from a local folder that is gone: the known row moves along.
            var fresh = new List<ScannedFile>();
            foreach (var f in scanned)
            {
                if (IsNew(f.RelPath) && MovedFrom(source, f, movedIds, seen) is { } old)
                {
                    // The row it was listed with makes way for the one that knows everything about it.
                    _repo.DeleteListed(source.Id, [f.RelPath]);
                    _repo.Move(old, source.Id, f.RelPath, f.Mtime);
                    movedIds.Add(old);
                }
                else fresh.Add(f);
            }
            _repo.Upsert(source.Id, fresh);
            BatchRead?.Invoke(source);
            done += chunk.Length;
            progress?.Report($"Reading the new photos and videos of {source.Name}: {done}/{todo.Count}");
        }

        var gone = known.Values.Where(k => !k.IsMissing && !seen.Contains(k.RelPath) && !movedIds.Contains(k.Id)).ToList();
        // Listed by an earlier reading that did not end, and gone since: never read, nothing to keep of them.
        _repo.DeleteListed(source.Id, gone.Where(k => k.IsListed).Select(k => k.RelPath));
        var missing = gone.Where(k => !k.IsListed).Select(k => k.Id).ToList();
        _repo.SetMissing(missing, true);
        _repo.SetLastScan(source.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var added = todo.Count(t => IsNew(t.Path));
        return new ScanResult(added - movedIds.Count, todo.Count - added, missing.Count, seen.Count, movedIds.Count);
    }

    private static string LocalOf(Source source, Cloud.RemoteFile f) => Path.Combine(source.Root, f.Path.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>A file as the listing tells it: its name, its size, and the date its path says (else when it was uploaded).</summary>
    private static ScannedFile Listed(Cloud.RemoteFile f)
    {
        var uploaded = MediaProbe.ToTakenAt(f.ModTime.LocalDateTime);
        return new ScannedFile(f.Path, FileTypes.KindOf(f.Path)!.Value, f.Size, f.ModTime.ToUnixTimeMilliseconds(), null,
            PathDate.TakenAt(f.Path, uploaded) ?? uploaded, null, null, null, null, null, null, TakenFromFile: true);
    }

    /// <summary>Folders of other applications (thumbnail caches, editors' previews) are not part of the library.</summary>
    public static bool IsIgnored(string rel)
    {
        foreach (var part in rel.Split('/'))
        {
            if (part.StartsWith('.') || part.StartsWith("@ea", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("#recycle", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
