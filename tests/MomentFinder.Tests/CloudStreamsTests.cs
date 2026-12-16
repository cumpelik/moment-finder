using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.Media;

namespace MomentFinder.Tests;

/// <summary>A video of a cloud folder read in parts through the gate on this computer, without downloading it.</summary>
[Collection("Cloud")]
public class CloudStreamsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileInTheCloudIsReadInPartsWithoutDownloadingIt(bool encrypted)
    {
        Assert.SkipUnless(Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
        using var streams = service.Streams;
        var cloud = await service.AddFolderAsync("Home", Path.Combine(lib.Root, "cloud"), encrypted ? "correct horse battery" : null, ct, encrypt: encrypted);
        // A name with a space and letters that have to be escaped in an address.
        const string rel = "2024/Léto u moře/first day #1.mp4";
        var bytes = RandomNumberGenerator.GetBytes(3_000_000);
        var local = Path.Combine(lib.Root, "video.bin");
        await File.WriteAllBytesAsync(local, bytes, ct);
        await service.Rclone.UploadAsync(local, CloudService.Join(cloud.Remote, "Videos/" + rel), ct);
        var source = service.AddCloudSource(cloud.Id, "Videos");
        var item = new MediaItem { Id = 1, SourceId = source.Id, RelPath = rel, Kind = MediaKind.Video, Size = bytes.Length, SourceRoot = source.Root, SourceRemote = source.Remote };

        Assert.Null(MediaFiles.LocalNow(item));
        var url = await streams.UrlAsync(item, ct);
        Assert.NotNull(url);
        Assert.StartsWith("http://127.0.0.1:", url);

        using var http = new HttpClient();
        // A part from the middle, as a player asks for it after a jump.
        using var request = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(1_000_000, 1_099_999) } };
        using var part = await http.SendAsync(request, ct);
        Assert.Equal(System.Net.HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(bytes[1_000_000..1_100_000], await part.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal(bytes, await http.GetByteArrayAsync(url, ct));
        // Another file of the folder comes from the same gate; nothing was put into the library's own cache.
        Assert.StartsWith(url[..url.LastIndexOf("/2024/", StringComparison.Ordinal)],
            await streams.UrlAsync(new MediaItem { RelPath = "other.mp4", SourceRoot = source.Root, SourceRemote = source.Remote }, ct));
        Assert.False(File.Exists(item.FullPath));
        // Without the path nobody else knows, nothing is served.
        var port = new Uri(url).Port;
        using var guess = await http.GetAsync($"http://127.0.0.1:{port}/Videos/", ct);
        Assert.False(guess.IsSuccessStatusCode);

        // Closed with the application: nothing listens there any more.
        streams.Dispose();
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(System.Net.IPAddress.Loopback, port, ct);
                await Task.Delay(100, ct);
            }
        });
        Assert.Null(await streams.UrlAsync(item, ct));
    }

    [Fact]
    public async Task AFolderThatCannotBeServedGivesNoAddress()
    {
        Assert.SkipUnless(Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
        using var streams = service.Streams;
        streams.StartTimeout = TimeSpan.FromSeconds(3);
        // A storage rclone does not know: the gate does not start, the caller downloads the file as before.
        Assert.Null(await streams.UrlAsync(new MediaItem { RelPath = "a.mp4", SourceRoot = lib.Root, SourceRemote = "nowhere:bucket/videos" }, ct));
        // A local file has no address at all.
        Assert.Null(await streams.UrlAsync(new MediaItem { RelPath = "a.mp4", SourceRoot = lib.Root }, ct));
    }

    /// <summary>
    /// A folder added from the cloud is in the library as soon as it is listed (its folders and files, dated by their
    /// paths), and its videos are read through the gate: nothing of them is downloaded.
    /// </summary>
    [Fact]
    public async Task ACloudFolderShowsAtOnceAndItsVideosAreNotDownloaded()
    {
        Assert.SkipUnless(Rclone.IsAvailable && FFmpeg.IsAvailable, "rclone or ffmpeg is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
        using var streams = service.Streams;
        var cloud = await service.AddFolderAsync("Home", Path.Combine(lib.Root, "cloud"), null, ct);
        var video = Path.Combine(lib.Root, "clip.mp4");
        var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            ArgumentList =
            {
                "-v", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=10:duration=3",
                "-metadata", "creation_time=2021-07-04T12:00:00Z", "-pix_fmt", "yuv420p", video,
            },
        };
        await System.Diagnostics.Process.Start(psi)!.WaitForExitAsync(ct);
        await service.Rclone.UploadAsync(video, CloudService.Join(cloud.Remote, "Cams/2019-08 Hory/clip one.mp4"), ct);
        var photo = lib.AddPhoto("p.jpg");
        await service.Rclone.UploadAsync(photo, CloudService.Join(cloud.Remote, "Cams/2019-08 Hory/p.jpg"), ct);
        var added = service.AddCloudSource(cloud.Id, "Cams");
        var source = lib.Repo.ListSources().Single(s => s.Id == added.Id);

        var listed = new List<KnownFile>();
        var scanner = new LibraryScanner(lib.Repo, service.Rclone) { VideoStream = streams.UrlAsync };
        var progress = new SyncProgress(m =>
        {
            if (m.EndsWith(": 0/2", StringComparison.Ordinal)) listed.AddRange(lib.Repo.KnownFiles(source.Id).Values);
        });
        var scan = await scanner.ScanAsync(source, progress, ct);

        // Before anything was read: both files, known only by their names, dated by their folder.
        Assert.Equal(["2019-08 Hory/clip one.mp4", "2019-08 Hory/p.jpg"], listed.Select(k => k.RelPath).Order());
        Assert.All(listed, k => Assert.True(k.IsListed));
        Assert.Equal(2, scan.Added);
        var items = lib.Repo.Query(new MediaFilter());
        Assert.Equal(2, items.Count);
        Assert.All(lib.Repo.KnownFiles(source.Id).Values, k => Assert.False(k.IsListed));
        var clip = items.Single(i => i.IsVideo);
        Assert.Equal(MediaProbe.QuickHash(video, new FileInfo(video).Length), clip.QuickHash);
        Assert.InRange(clip.DurationMs ?? 0, 2900, 3100);
        Assert.Equal((320, 2021), (clip.Width, clip.Taken.Year));
        // The video was read where it is; the photo came into the cache.
        Assert.False(File.Exists(clip.FullPath));
        Assert.True(File.Exists(items.Single(i => !i.IsVideo).FullPath));
        // Read now: the next reading has nothing to do.
        var again = await scanner.ScanAsync(source, null, ct);
        Assert.Equal((0, 0), (again.Added, again.Changed));
    }

    /// <summary>Reports on the calling thread (Progress posts to the thread pool, too late to look at the library then).</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
