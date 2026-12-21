using MomentFinder.Cloud;
using MomentFinder.Data;
using MomentFinder.Media;

namespace MomentFinder.Library;

/// <summary>How far a folder prepared for watching is (its folders with it).</summary>
public sealed record PreparedState(FolderRef Place, int Total, int Ready, long BytesLeft, int Failed = 0)
{
    /// <summary>Nothing more comes: everything is here, but what could not be brought (Failed).</summary>
    public bool Done => Ready + Failed >= Total;
}

/// <summary>
/// Folders of the cloud prepared for watching: everything in them is brought to this computer before it is played
/// (a 360 video gets its light playing copy, and its original may go again), so an evening of watching does not
/// wait for downloads. What is prepared stays, beyond the cache's limit, until the disk runs short of space; then
/// the least recently played goes first. Kept for this computer only (a setting, not a fact of the library).
/// </summary>
public sealed class PreparedFolders
{
    private const string Setting = "prepared_folders";

    private readonly Database _db;
    private readonly MediaRepository _repo;

    public PreparedFolders(Database db, MediaRepository repo)
    {
        _db = db;
        _repo = repo;
        MediaFiles.KeptFiles = KeptFiles;
        Proxy360.KeptIds = KeptIds;
    }

    /// <summary>What could not be brought here (not downloaded, no playing copy): not tried again until the folders change.</summary>
    private readonly HashSet<long> _failed = [];

    public void Failed(long mediaId)
    {
        lock (_failed) _failed.Add(mediaId);
    }

    private bool HasFailed(long mediaId)
    {
        lock (_failed) return _failed.Contains(mediaId);
    }

    /// <summary>Folders were added or released (raised on the caller's thread).</summary>
    public event Action? Changed;

    /// <summary>Goes up with every change of the folders: work started for the ones before can stop.</summary>
    public int Version { get; private set; }

    /// <summary>The folders prepared or being prepared, in the order they were asked for.</summary>
    public List<FolderRef> Folders()
    {
        var folders = new List<FolderRef>();
        foreach (var line in (_db.GetSetting(Setting) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && long.TryParse(line[..colon], out var sourceId)) folders.Add(new FolderRef(sourceId, line[(colon + 1)..]));
        }
        return folders;
    }

    private void Save(List<FolderRef> folders)
    {
        _db.SetSetting(Setting, folders.Count == 0 ? null : string.Join('\n', folders.Select(f => $"{f.SourceId}:{f.Folder}")));
        _items = null;
        lock (_failed) _failed.Clear();
        Version++;
        Changed?.Invoke();
    }

    /// <summary>The folder is prepared, or inside one that is.</summary>
    public bool Covers(FolderRef place) => Folders().Any(f => Inside(place, f));

    /// <summary>The place (a folder, or a file's path) is the folder or in it.</summary>
    public static bool Inside(FolderRef place, FolderRef folder) =>
        place.SourceId == folder.SourceId && (folder.Folder.Length == 0 || place.Folder == folder.Folder ||
                                               place.Folder.StartsWith(folder.Folder + "/", StringComparison.Ordinal));

    /// <summary>These folders are prepared from now on (a folder inside one already prepared adds nothing).</summary>
    public void Add(IEnumerable<FolderRef> places)
    {
        var folders = Folders();
        foreach (var place in places.Select(p => p with { Folder = p.Folder.Trim('/') }))
        {
            if (folders.Any(f => Inside(place, f))) continue;
            // A folder inside the new one is part of it now.
            folders.RemoveAll(f => Inside(f, place));
            folders.Add(place);
        }
        Save(folders);
    }

    /// <summary>
    /// Released: what was brought for them stays in the cache as anything else (it goes when the cache needs room).
    /// A folder inside a prepared one releases that one.
    /// </summary>
    public void Release(IEnumerable<FolderRef> places)
    {
        var folders = Folders();
        foreach (var place in places.Select(p => p with { Folder = p.Folder.Trim('/') }))
            folders.RemoveAll(f => Inside(place, f) || Inside(f, place));
        Save(folders);
    }

    // ---- what is in them ----

    private List<MediaItem>? _items;
    private DateTime _itemsAt;

    /// <summary>The photos and videos of the prepared folders (read again now and then: folders change).</summary>
    private List<MediaItem> Items()
    {
        var items = _items;
        if (items != null && DateTime.UtcNow - _itemsAt < TimeSpan.FromMinutes(1)) return items;
        var folders = Folders();
        items = folders.Count == 0 ? [] : _repo.Query(new MediaFilter { Folders = folders }).Where(i => i.Remote != null).ToList();
        _items = items;
        _itemsAt = DateTime.UtcNow;
        return items;
    }

    /// <summary>A 360 video plays from its light copy: that copy is what is kept of it, not the original.</summary>
    public static bool PlaysFromCopy(MediaItem item) => item.IsVideo && Fisheye360.IsDualFisheye(item.RelPath);

    /// <summary>On this computer, ready to be played without waiting.</summary>
    public static bool IsReady(MediaItem item) => PlaysFromCopy(item) ? Proxy360.Has(item) : MediaFiles.IsHere(item);

    private IReadOnlySet<string> KeptFiles() =>
        Items().Where(i => !PlaysFromCopy(i)).Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private IReadOnlySet<long> KeptIds() => Items().Where(PlaysFromCopy).Select(i => i.Id).ToHashSet();

    /// <summary>What still has to come: the folders in their order, each one's photos and videos as they were taken.</summary>
    public List<MediaItem> Waiting()
    {
        var items = Items();
        var folders = Folders();
        return items.Where(i => !HasFailed(i.Id) && !IsReady(i))
            .OrderBy(i => folders.FindIndex(f => Inside(new FolderRef(i.SourceId, i.RelPath), f)))
            .ThenBy(i => i.TakenAt).ToList();
    }

    /// <summary>How far each prepared folder is.</summary>
    public List<PreparedState> States()
    {
        var items = Items();
        return Folders().Select(f =>
        {
            var inside = items.Where(i => Inside(new FolderRef(i.SourceId, i.RelPath), f)).ToList();
            var notHere = inside.Where(i => !IsReady(i)).ToList();
            var failed = notHere.Count(i => HasFailed(i.Id));
            return new PreparedState(f, inside.Count, inside.Count - notHere.Count,
                notHere.Where(i => !HasFailed(i.Id)).Sum(i => Math.Max(0, i.Size)), failed);
        }).ToList();
    }

    /// <summary>The photos and videos of these folders and what of them is not here yet: said before they are prepared.</summary>
    public (int Count, long BytesLeft) Size(IReadOnlyList<FolderRef> places)
    {
        var items = _repo.Query(new MediaFilter { Folders = places }).Where(i => i.Remote != null).ToList();
        return (items.Count, items.Where(i => !IsReady(i)).Sum(i => Math.Max(0, i.Size)));
    }
}
