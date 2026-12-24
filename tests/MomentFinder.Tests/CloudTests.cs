using Dapper;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.People;

namespace MomentFinder.Tests;

/// <summary>One at a time with the other cloud tests: the cloud files of the app are reached through one shared rclone setup.</summary>
[Collection("Cloud")]
public class CloudTests
{
    [Theory]
    [InlineData("https://login.microsoftonline.com/common/oauth2/v2.0/authorize?client_id=x&state=s",
        "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?client_id=x&state=s&prompt=select_account")]
    [InlineData("https://accounts.google.com/o/oauth2/auth?access_type=offline&prompt=consent&state=s",
        "https://accounts.google.com/o/oauth2/auth?access_type=offline&prompt=consent%20select_account&state=s")]
    [InlineData("https://a.example/auth?prompt=select_account", "https://a.example/auth?prompt=select_account")]
    public void SignInAsksForTheAccount(string url, string expected) => Assert.Equal(expected, Rclone.WithAccountChoice(url));

    [Theory]
    // Seen on a notebook waking up: the name of the storage not found yet, then the connection given up.
    [InlineData("""2026/12/20 02:37:37 NOTICE: Failed to lsjson with 2 errors: last error was: error in ListJSON: operation error S3: ListObjectsV2, https response error StatusCode: 0, RequestID: , HostID: , request send failed, Get "https://s3.eu-central-2.idrivee2.com/family-media?prefix=x": dial tcp: lookup s3.eu-central-2.idrivee2.com: no such host""", true)]
    [InlineData("2026/12/20 06:10:24 NOTICE: Failed to lsjson with 2 errors: last error was: error in ListJSON: operation error S3: ListObjectsV2, https response error StatusCode: 200, RequestID: 18F2DDF55B4EB755, HostID: , deserialization failed, failed to decode response body, read tcp 192.168.0.198:57211->217.68.147.131:443: wsarecv: A connection attempt failed because the connected party did not properly respond after a period of time.", true)]
    [InlineData("operation error S3: ListObjectsV2, https response error StatusCode: 403, api error SignatureDoesNotMatch", false)]
    [InlineData("directory not found", false)]
    public void NoNetworkIsToldFromAStorageSayingNo(string error, bool unreachable) => Assert.Equal(unreachable, Rclone.Unreachable(error));

    [Fact]
    public async Task SignInPageIsThereAfterRcloneEnded()
    {
        // rclone: takes the code and ends without an answer, as it does.
        var rclone = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        rclone.Start();
        var port = ((System.Net.IPEndPoint)rclone.LocalEndpoint).Port;
        var asked = new List<string>();
        var serving = Task.Run(async () =>
        {
            using var client = await rclone.AcceptTcpClientAsync();
            var buffer = new byte[4096];
            var read = await client.GetStream().ReadAsync(buffer);
            asked.Add(System.Text.Encoding.ASCII.GetString(buffer, 0, read).Split(' ')[1]);
            rclone.Stop();
        });
        using var relay = SignInRelay.Start(port, "OneDrive");
        if (relay == null) return; // No IPv6 here.
        using var http = new HttpClient();
        var page = await http.GetStringAsync($"http://[::1]:{port}/?code=abc&state=s");
        Assert.Contains("Signed in to OneDrive", page);
        await serving;
        Assert.Equal(["/?code=abc&state=s"], asked);
        // The tab asks again: the page again, and rclone is not asked twice.
        Assert.Contains("Signed in", await http.GetStringAsync($"http://[::1]:{port}/?code=abc&state=s"));
        Assert.Single(asked);
    }

    [Fact]
    public void CacheKeepsTheLatelyUsedAndDropsLeftParts()
    {
        using var lib = new TestLibrary();
        _ = new CloudService(lib.Paths, lib.Db, lib.Repo);
        var cache = Path.Combine(lib.Paths.CacheDir, "cloud", "5");
        Directory.CreateDirectory(cache);
        string Put(string name, int kb, int minutesAgo)
        {
            var path = Path.Combine(cache, name);
            File.WriteAllBytes(path, new byte[kb * 1024]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
            return path;
        }
        var oldest = Put("a.mts", 600, 30);
        var older = Put("b.mts", 600, 20);
        var latest = Put("c.mts", 600, 10);
        var left = Put("d.mts.1a2b3c4d.partial", 10, 1);
        var limit = MediaFiles.CacheLimitGb;
        MediaFiles.CacheLimitGb = 1300.0 / 1024 / 1024;
        try
        {
            MediaFiles.TrimCache();
        }
        finally
        {
            MediaFiles.CacheLimitGb = limit;
        }
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(older));
        Assert.True(File.Exists(latest));
        Assert.False(File.Exists(left));
    }

    [Theory]
    [InlineData("12.5 MiB", 13107200)]
    [InlineData("0 B", 0)]
    [InlineData("1.000 GiB", 1073741824)]
    [InlineData("512 KiB", 524288)]
    public void RcloneSizes(string text, long bytes) => Assert.Equal(bytes, Rclone.ParseSize(text));

    [Theory]
    [InlineData("2026/11/21 10:00:49 NOTICE: 341.238 MiB / 1.367 GiB, 24%, 13.688 MiB/s, ETA 1m17s (xfr#0/11)",
        24, "341 MB of 1.4 GB, 13 MB/s, 1 min 17 s left, 0 of 11 files done")]
    [InlineData("2026/11/21 10:00:49 NOTICE: 0 B / 2.000 GiB, 0%, 0 B/s, ETA -", 0, "0 KB of 2 GB")]
    [InlineData("Transferred: 12.5 KiB / 100 KiB, 12%, 1.2 KiB/s, ETA 1h2m3s", 12, "12 KB of 100 KB, 1 KB/s, 1 h 2 min left")]
    public void CopyProgressIsSaidInWords(string line, int percent, string text)
    {
        var p = Rclone.ParseStats(line)!;
        Assert.Equal(percent, p.Percent);
        Assert.Equal(text, p.Text);
    }

    [Fact]
    public void ANewLibraryHasNoMirrors()
    {
        using var lib = new TestLibrary();
        Assert.Empty(new CloudService(lib.Paths, lib.Db, lib.Repo).Mirrors());
    }

    [Fact]
    public void JoinRemotePaths()
    {
        Assert.Equal("mlx:Family", CloudService.Join("mlx:", "Family"));
        Assert.Equal("mlx:bucket/MomentFinder/Family/a.jpg", CloudService.Join("mlx:bucket/MomentFinder", "Family/a.jpg"));
    }

    /// <summary>
    /// The whole backup story with a folder as the cloud: encrypted mirror, nothing readable in the cloud,
    /// a second library on "another computer" reads it back, and names come back from the index backup.
    /// </summary>
    [Fact]
    public async Task EncryptedMirrorRestoreAndImport()
    {
        Assert.SkipUnless(Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        using var lib = new TestLibrary();
        lib.AddPhoto("2024/IMG_0001.jpg", color: "red");
        lib.AddPhoto("2024/IMG_0002.jpg", color: "blue");
        var source = lib.AddSource();
        await lib.ScanAsync(source);
        var people = new PeopleRepository(lib.Db);
        var item = lib.Repo.Query(new MediaFilter()).First(i => i.FileName == "IMG_0001.jpg");
        var faceId = people.ReplaceDetections(item.Id,
            [new NewDetection(Analysis.DetectionKind.Face, 0, 0.1f, 0.1f, 0.2f, 0.2f, 0.9f, 0.9f, new float[16], null, null)])[0];
        people.Confirm([faceId], people.CreatePerson("Eva").Id);

        var cloudDir = Path.Combine(lib.Root, "cloud");
        var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
        var cloud = await service.AddFolderAsync("Backup", cloudDir, "correct horse battery", ct);
        service.BackupCloud = cloud;
        var mirror = await service.AddMirrorAsync(source.Id, cloud.Id, false, ct);
        await service.MirrorAsync(mirror.Id, null, ct);

        var stored = Directory.GetFiles(cloudDir, "*", SearchOption.AllDirectories);
        Assert.True(stored.Length >= 3); // two photos and the index
        Assert.DoesNotContain(stored, f => f.Contains("IMG_", StringComparison.Ordinal) || f.Contains("library", StringComparison.Ordinal));

        // Another computer: same folder, same password.
        using var other = new TestLibrary();
        var service2 = new CloudService(other.Paths, other.Db, other.Repo);
        await Assert.ThrowsAsync<RcloneException>(() => service2.AddFolderAsync("Wrong", cloudDir, "wrong password!", ct));
        var cloud2 = await service2.AddFolderAsync("Backup", cloudDir, "correct horse battery", ct);
        // The mirror sits under the name of the computer that made it.
        var folder = $"{DeviceInfo.Safe(Environment.MachineName)}/test";
        Assert.Equal([folder], await service2.FoldersAsync(cloud2.Id, ct));

        var restored = Path.Combine(other.Root, "restored");
        await service2.RestoreAsync(cloud2.Id, folder, restored, null, ct);
        Assert.Equal(File.ReadAllBytes(Path.Combine(lib.MediaDir, "2024", "IMG_0001.jpg")),
            File.ReadAllBytes(Path.Combine(restored, "2024", "IMG_0001.jpg")));

        // Browse the cloud folder as a source, then import the names.
        var cloudSource = service2.AddCloudSource(cloud2.Id, folder);
        var scan = await new LibraryScanner(other.Repo, service2.Rclone).ScanAsync(other.Repo.ListSources().Single(s => s.Id == cloudSource.Id), null, ct);
        Assert.Equal(2, scan.Added);
        var index = await service2.DownloadIndexAsync(cloud2.Id, ct);
        var result = new IndexImport(other.Db).Import(index!);
        Assert.Equal(2, result.MatchedItems);
        var eva = new PeopleRepository(other.Db).ListPersons().Single();
        Assert.Equal("Eva", eva.Name);
        Assert.Equal(1, eva.MediaCount);
    }

    [Fact]
    public async Task ImportDoesNotSendAnalyzedPhotosToBeAnalyzedAgain()
    {
        // The library a computer had before it joined the family's: the people analysis did not get to this photo.
        using var before = new TestLibrary();
        before.AddPhoto("house.jpg", color: "green");
        await before.ScanAsync(before.AddSource());
        // The family's library: the same photo, analyzed, nobody on it.
        using var lib = new TestLibrary();
        lib.AddPhoto("house.jpg", color: "green");
        await lib.ScanAsync(lib.AddSource());
        var id = lib.Repo.Query(new MediaFilter()).Single().Id;
        lib.Repo.SetPeopleVersion(id, Indexer.PeopleVersion);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var result = new IndexImport(lib.Db).Import(before.Paths.DbPath);

        Assert.Equal(1, result.MatchedItems);
        using var c = lib.Db.Open();
        Assert.Equal(Indexer.PeopleVersion, c.ExecuteScalar<int>("SELECT people_version FROM media WHERE id=@id", new { id }));
    }

    [Fact]
    public void RecoveryStringRoundTrip()
    {
        var recovery = new Recovery("Family", "ml12345678c:.medialens", new()
        {
            ["ml12345678"] = new() { ["type"] = "s3", ["secret_access_key"] = "s3cr3t/+=", ["endpoint"] = "https://e2.example.com" },
            ["ml12345678c"] = new() { ["type"] = "crypt", ["remote"] = "ml12345678:bucket/media-lens-abc", ["password"] = "obscured" },
        });
        var text = RecoveryString.Encode(recovery);
        Assert.StartsWith("MLR1.", text);
        Assert.DoesNotContain("s3cr3t", text);
        // Pasted from a mail: broken into lines, with spaces around.
        var back = RecoveryString.Parse("  " + text[..30] + "\r\n" + text[30..] + " \n")!;
        Assert.Equal(recovery.BackupRoot, back.BackupRoot);
        Assert.Equal("s3cr3t/+=", back.Remotes["ml12345678"]["secret_access_key"]);
        Assert.Null(RecoveryString.Parse("MLR1.not a string"));
        Assert.Null(RecoveryString.Parse("something else"));
    }

    /// <summary>
    /// Losing the computer: the library is backed up to the cloud, and a new computer with nothing but the recovery
    /// string has it back, with people, thumbnails and search data, and browses the mirrored folder from the cloud.
    /// </summary>
    [Fact]
    public async Task RecoveryStringBringsTheLibraryBack()
    {
        Assert.SkipUnless(Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-cloud-" + Guid.NewGuid().ToString("N"));
        try
        {
            string recoveryText;
            long itemId;
            byte[] original;
            using (var lib = new TestLibrary())
            {
                original = File.ReadAllBytes(lib.AddPhoto("2024/IMG_0001.jpg", color: "red"));
                lib.AddPhoto("2024/IMG_0002.jpg", color: "blue");
                var source = lib.AddSource();
                await lib.ScanAsync(source);
                var item = lib.Repo.Query(new MediaFilter()).First(i => i.FileName == "IMG_0001.jpg");
                itemId = item.Id;
                var people = new PeopleRepository(lib.Db);
                var face = people.ReplaceDetections(item.Id,
                    [new NewDetection(Analysis.DetectionKind.Face, 0, 0.1f, 0.1f, 0.2f, 0.2f, 0.9f, 0.9f, new float[16], null, null)])[0];
                people.Confirm([face], people.CreatePerson("Eva").Id);
                Directory.CreateDirectory(Path.GetDirectoryName(lib.Paths.ThumbPath(item.Id))!);
                File.WriteAllText(lib.Paths.ThumbPath(item.Id), "thumbnail");
                File.WriteAllText(Path.Combine(lib.Paths.VectorDir, "scene.vec"), "vectors");
                lib.Db.SetSetting("tile_size", "222");

                var service = new CloudService(lib.Paths, lib.Db, lib.Repo);
                // The library's cloud stores it as it is; a second cloud (for photos) is encrypted, its key made here.
                var cloud = await service.AddFolderAsync("Library", cloudDir, null, ct, encrypt: false);
                Assert.False(cloud.Encrypted);
                var photos = await service.AddFolderAsync("Photos", cloudDir + "-photos", null, ct);
                Assert.True(photos.Encrypted);
                // Adding a cloud does not move the library into it: that is a choice of its own.
                Assert.Null(service.BackupCloud);
                service.BackupCloud = cloud;
                await service.MirrorAsync((await service.AddMirrorAsync(source.Id, cloud.Id, false, ct)).Id, null, ct);
                Assert.Equal("OK", service.Backup.LastResult);
                var stored = Directory.GetFiles(cloudDir, "*", SearchOption.AllDirectories);
                Assert.Contains(stored, f => Path.GetFileName(f) == "library.db");
                Assert.Contains(stored, f => Path.GetFileName(f) == "scene.vec");
                // The clouds' settings hold the keys of every cloud: nowhere readable, by name or by content.
                Assert.DoesNotContain(stored, f => f.Contains("rclone", StringComparison.Ordinal));
                Assert.DoesNotContain(stored, f => new FileInfo(f).Length < 100_000 && File.ReadAllText(f).Contains("type = crypt", StringComparison.Ordinal));
                recoveryText = await service.RecoveryStringAsync(cloud, ct);
                // A backup stopped (paused, the application ended) is not taken for one that was made.
                var lastAt = service.Backup.LastAt;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.Backup.RunAsync(cloud, full: true, null, new CancellationToken(true)));
                Assert.Equal((lastAt, "OK"), (service.Backup.LastAt, service.Backup.LastResult));
            }
            // The old computer is gone, with the folder of photos.

            using var other = new TestLibrary();
            var restore = new LibraryRestore(other.Paths);
            var recovery = RecoveryString.Parse(recoveryText)!;
            var found = Assert.Single(await restore.FindAsync(recovery, ct));
            Assert.Equal(DeviceInfo.Safe(Environment.MachineName), found.Computer);
            // The copy runs on its own (the window that started it may close) and says how far it is.
            var steps = new List<LibraryRestore.Step>();
            await CopyAsync(restore, () => restore.Start(recovery, found, thumbnails: true), steps);
            Assert.True(restore.State == LibraryRestore.CopyState.Ready, restore.Error);
            Assert.Contains(steps, s => s is { Number: 3, Of: 3, What: "the thumbnails" });

            // MomentFinder ended in the middle of the thumbnails: the next start keeps what came and goes on.
            var pending = Path.Combine(other.Paths.DataDir, "restore-pending");
            File.Delete(Path.Combine(pending, "ready"));
            Directory.Delete(Path.Combine(pending, "thumbs"), true);
            Assert.False(LibraryRestore.ApplyPending(other.Paths));
            var again = new LibraryRestore(other.Paths);
            steps.Clear();
            await CopyAsync(again, () => Assert.True(again.Resume()), steps);
            Assert.True(again.State == LibraryRestore.CopyState.Ready, again.Error);
            // The index came whole before: not downloaded again.
            Assert.DoesNotContain(steps, s => s.Number == 1);

            // The next start.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Assert.Equal(LibraryRestore.CopyState.Ready, new LibraryRestore(other.Paths).State);
            Assert.True(LibraryRestore.ApplyPending(other.Paths));
            var db = new Data.Database(other.Paths.DbPath);
            LibraryRestore.AdaptToThisComputer(other.Paths, db);
            var repo = new MediaRepository(db);
            // Said once: from where, and what became of the folders.
            var restored = LibraryRestore.LastRestored(db)!;
            Assert.Equal((found.Computer, 1, 0, false), (restored.Computer, restored.FromCloud, restored.Away, restored.ReplacedOwn));
            LibraryRestore.ForgetRestored(db);
            Assert.Null(LibraryRestore.LastRestored(db));

            Assert.Equal("222", db.GetSetting("tile_size"));
            Assert.Equal("Eva", new PeopleRepository(db).ListPersons().Single().Name);
            Assert.Equal("thumbnail", File.ReadAllText(other.Paths.ThumbPath(itemId)));
            Assert.Equal("vectors", File.ReadAllText(Path.Combine(other.Paths.VectorDir, "scene.vec")));
            // The folder is not on this computer: it is browsed from the cloud, the same items under the same ids.
            var cloudSource = Assert.Single(repo.ListSources());
            Assert.Equal(SourceKinds.Cloud, cloudSource.Kind);
            var service2 = new CloudService(other.Paths, db, repo);
            Assert.Empty(service2.Mirrors());
            // The library's backup is the other computer's: this one does not upload its copy again by itself.
            Assert.Null(service2.BackupCloud);
            // Both clouds are known again, with their keys.
            Assert.Equal(["Library", "Photos"], service2.Clouds().Select(c => c.Name));
            await service2.Rclone.TestAsync(service2.Clouds().Single(c => c.Name == "Photos").Remote, ct);
            var scan = await new LibraryScanner(repo, service2.Rclone).ScanAsync(cloudSource, null, ct);
            Assert.Equal((0, 0, 0, 2), (scan.Added, scan.Changed, scan.Missing, scan.Total));
            var copied = repo.Query(new MediaFilter()).Single(i => i.Id == itemId);
            Assert.Equal("2024/IMG_0001.jpg", copied.RelPath);
            // Opened: the original comes from the cloud into the cache.
            Assert.Equal(original, File.ReadAllBytes(await MediaFiles.LocalPathAsync(copied, ct)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var dir in new[] { cloudDir, cloudDir + "-photos" })
                try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>Starts a copy and waits until it is no longer copying, collecting its steps.</summary>
    private static async Task CopyAsync(LibraryRestore restore, Action start, List<LibraryRestore.Step> steps)
    {
        var done = new TaskCompletionSource();
        restore.Changed += () =>
        {
            lock (steps)
                if (restore.Now is { } step) steps.Add(step);
            if (restore.State != LibraryRestore.CopyState.Copying) done.TrySetResult();
        };
        start();
        await done.Task.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
    }
}
