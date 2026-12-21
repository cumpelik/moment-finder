using MomentFinder.Cloud;
using MomentFinder.Library;

namespace MomentFinder.Tests;

/// <summary>Folders of the cloud prepared for watching: brought here, kept beyond the cache's limit, released on the user's word.</summary>
[Collection("Cloud")]
public class PreparedFoldersTests
{
    [Fact]
    public async Task APreparedFolderComesHereAndStaysUntilReleased()
    {
        Assert.SkipUnless(Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        var cloudDir = Path.Combine(lib.Root, "cloud");
        foreach (var (rel, color) in new[] { ("Photos/2024/Ski/a.jpg", "red"), ("Photos/2024/Ski/day2/b.jpg", "blue"), ("Photos/2025/c.jpg", "green") })
        {
            var made = lib.AddPhoto(Guid.NewGuid().ToString("N") + ".jpg", color: color);
            var path = Path.Combine(cloudDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(made, path);
        }
        var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
        var cloud = await service.AddFolderAsync("Home", cloudDir, null, ct, encrypt: false);
        var added = service.AddCloudSource(cloud.Id, "Photos");
        var source = lib.Repo.ListSources().First(s => s.Id == added.Id);
        await new LibraryScanner(lib.Repo, service.Rclone).ScanAsync(source, null, ct);
        var limit = MediaFiles.CacheLimitGb;
        var prepared = new PreparedFolders(lib.Db, lib.Repo);
        try
        {
            var indexer = new Indexer(lib.Paths, lib.Repo, service.Rclone) { Prepared = prepared };
            await indexer.RunUntilIdleAsync(scan: false, ct);
            MediaFiles.CacheLimitGb = 0;
            MediaFiles.TrimCache();
            MediaItem Item(string rel) => lib.Repo.Query(new MediaFilter { SourceId = source.Id }).Single(i => i.RelPath == rel);
            Assert.False(MediaFiles.IsHere(Item("2024/Ski/a.jpg")));

            // The trip is prepared: a folder in it is covered, the other year is not.
            prepared.Add([new FolderRef(source.Id, "2024/Ski")]);
            Assert.True(prepared.Covers(new FolderRef(source.Id, "2024/Ski/day2")));
            Assert.False(prepared.Covers(new FolderRef(source.Id, "2025")));
            Assert.Equal(["2024/Ski/a.jpg", "2024/Ski/day2/b.jpg"], prepared.Waiting().Select(i => i.RelPath).Order(StringComparer.Ordinal));
            Assert.Equal(new PreparedState(new FolderRef(source.Id, "2024/Ski"), 2, 0, prepared.States()[0].BytesLeft), prepared.States()[0]);

            // The work brings it here; the cache over its limit keeps it, and lets the rest go.
            await indexer.RunUntilIdleAsync(scan: false, ct);
            await MediaFiles.LocalPathAsync(Item("2025/c.jpg"), ct);
            MediaFiles.TrimCache();
            Assert.Empty(prepared.Waiting());
            Assert.True(prepared.States()[0].Done);
            Assert.True(MediaFiles.IsHere(Item("2024/Ski/a.jpg")));
            Assert.True(MediaFiles.IsHere(Item("2024/Ski/day2/b.jpg")));
            Assert.False(MediaFiles.IsHere(Item("2025/c.jpg")));

            // Released (here by its folder inside): kept no longer, the cache lets it go like anything else.
            prepared.Release([new FolderRef(source.Id, "2024/Ski/day2")]);
            Assert.Empty(prepared.Folders());
            MediaFiles.TrimCache();
            Assert.False(MediaFiles.IsHere(Item("2024/Ski/a.jpg")));
        }
        finally
        {
            MediaFiles.CacheLimitGb = limit;
            MediaFiles.KeptFiles = null;
            Media.Proxy360.KeptIds = null;
        }
    }
}
