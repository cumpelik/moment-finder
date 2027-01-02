using Dapper;
using MomentFinder.Buckets;
using MomentFinder.Cloud;
using MomentFinder.Library;
using MomentFinder.People;
using MomentFinder.Sync;
using Xunit;

namespace MomentFinder.Tests;

/// <summary>One library on several computers: what the people decide is kept as facts under keys that mean the same everywhere.</summary>
[Collection("Cloud")]
public class SyncTests
{
    private static List<Change> Outbox(TestLibrary lib)
    {
        using var c = lib.Db.Open();
        return c.Query<Change>("SELECT obj AS Obj, field AS Field, value AS Value, hlc AS Hlc FROM outbox ORDER BY seq").ToList();
    }

    private static string? Fact(TestLibrary lib, string obj, string field)
    {
        using var c = lib.Db.Open();
        return FactStore.Get(c, null, obj, field);
    }

    private static string Uid(TestLibrary lib, string table, long id)
    {
        using var c = lib.Db.Open();
        return c.ExecuteScalar<string>($"SELECT uid FROM {table} WHERE id=@id", new { id })!;
    }

    [Fact]
    public async Task EveryDecisionIsAFactWithASharedKey()
    {
        using var lib = new TestLibrary();
        lib.AddPhoto("2024/a.jpg");
        lib.AddPhoto("2024/b.jpg");
        var source = lib.AddSource();
        await lib.ScanAsync(source);
        var items = lib.Repo.Query(new MediaFilter()).OrderBy(i => i.RelPath).ToList();
        // A photo's key is made of its folder and its place: another computer reading the folder finds the same.
        Assert.Equal(Keys.MediaUid(Uid(lib, "source", source.Id), "2024/a.jpg"), Uid(lib, "media", items[0].Id));

        var people = new PeopleRepository(lib.Db);
        var face = people.ReplaceDetections(items[0].Id,
            [new NewDetection(Analysis.DetectionKind.Face, 0, 0.1f, 0.2f, 0.3f, 0.4f, 0.9f, 0.9f, new float[16], null, null)])[0];
        var eva = people.CreatePerson("Eva");
        var evaKey = Keys.Person(Uid(lib, "person", eva.Id));
        Assert.Equal("Eva", Fact(lib, evaKey, "name"));
        var detection = Keys.Detection(Uid(lib, "media", items[0].Id), (int)Analysis.DetectionKind.Face, 0, 0.1, 0.2, 0.3, 0.4);

        people.Confirm([face], eva.Id);
        Assert.Equal(PersonFacts.Yes, Fact(lib, detection, Uid(lib, "person", eva.Id)));
        people.Reject([face], eva.Id);
        Assert.Equal(PersonFacts.No, Fact(lib, detection, Uid(lib, "person", eva.Id)));
        people.RenamePerson(eva.Id, "Eva Nová");
        Assert.Equal("Eva Nová", Fact(lib, evaKey, "name"));

        var buckets = new BucketService(lib.Db, lib.Repo);
        var book = buckets.Create("Book");
        var bookKey = Keys.Bucket(Uid(lib, "bucket", book.Id));
        buckets.Add(book.Id, [items[0].Id, items[1].Id]);
        var itemB = Keys.BucketItem(Uid(lib, "bucket", book.Id), Uid(lib, "media", items[1].Id));
        Assert.Equal(("1", "2"), (Fact(lib, itemB, "in"), Fact(lib, itemB, "pos")));
        buckets.Reorder(book.Id, [items[1].Id, items[0].Id]);
        Assert.Equal("1", Fact(lib, itemB, "pos"));
        buckets.Remove(book.Id, [items[1].Id]);
        Assert.Equal("0", Fact(lib, itemB, "in"));
        buckets.Delete(book.Id);
        Assert.Equal("1", Fact(lib, bookKey, "deleted"));

        // Everything waits to be sent, in order, each with a later time than the one before.
        var sent = Outbox(lib);
        Assert.True(sent.Count >= 12);
        Assert.Equal(sent.Select(s => s.Hlc).Order(StringComparer.Ordinal), sent.Select(s => s.Hlc));
        // A folder only on this disk is nobody else's business.
        Assert.DoesNotContain(sent, s => s.Obj.StartsWith("f:", StringComparison.Ordinal));
    }

    [Fact]
    public void MergedPersonIsFoundUnderTheNewKey()
    {
        using var lib = new TestLibrary();
        var people = new PeopleRepository(lib.Db);
        var eva = people.CreatePerson("Eva");
        var evicka = people.CreatePerson("Evička");
        var from = Uid(lib, "person", evicka.Id);
        people.MergePersons(evicka.Id, eva.Id);
        Assert.Equal(Uid(lib, "person", eva.Id), Fact(lib, Keys.Person(from), "into"));
        using var c = lib.Db.Open();
        Assert.Equal(Uid(lib, "person", eva.Id), c.ExecuteScalar<string>("SELECT into_uid FROM person_alias WHERE from_uid=@from", new { from }));
    }

    [Fact]
    public async Task ALibraryFromBeforeSharingKeepsWhatWasDecided()
    {
        using var lib = new TestLibrary();
        lib.AddPhoto("a.jpg");
        var source = lib.AddSource();
        await lib.ScanAsync(source);
        var item = lib.Repo.Query(new MediaFilter()).Single();
        var people = new PeopleRepository(lib.Db);
        var face = people.ReplaceDetections(item.Id,
            [new NewDetection(Analysis.DetectionKind.Face, 0, 0.1f, 0.2f, 0.3f, 0.4f, 0.9f, 0.9f, new float[16], null, null)])[0];
        var eva = people.CreatePerson("Eva");
        people.Confirm([face], eva.Id);
        // As if the library came from a version before sharing: no facts yet.
        using (var c = lib.Db.Open())
            c.Execute("DELETE FROM fact; DELETE FROM outbox; DELETE FROM setting WHERE key='facts_seeded';");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        var reopened = new Data.Database(lib.Paths.DbPath);
        using var r = reopened.Open();
        var evaUid = r.ExecuteScalar<string>("SELECT uid FROM person WHERE id=@Id", new { eva.Id })!;
        Assert.Equal("Eva", FactStore.Get(r, null, Keys.Person(evaUid), "name"));
        var detection = Keys.Detection(r.ExecuteScalar<string>("SELECT uid FROM media")!, (int)Analysis.DetectionKind.Face, 0, 0.1, 0.2, 0.3, 0.4);
        Assert.Equal(PersonFacts.Yes, FactStore.Get(r, null, detection, evaUid));
        // The oldest time: whatever anybody changes later wins; and nothing of it is sent (the first snapshot carries it).
        Assert.StartsWith("000000000000.0000.", r.ExecuteScalar<string>("SELECT MIN(hlc) FROM fact"));
        Assert.Equal(0, r.ExecuteScalar<long>("SELECT COUNT(*) FROM outbox"));
    }

    /// <summary>A computer of a shared library: its cloud is the folder both see.</summary>
    private static async Task<LibrarySync> SharedAsync(TestLibrary lib, string cloudDir, CancellationToken ct)
    {
        var service = new Cloud.CloudService(lib.Paths, lib.Db, lib.Repo);
        service.BackupCloud = await service.AddFolderAsync("Home", cloudDir, null, ct, encrypt: false);
        lib.Db.SetSetting(LibrarySync.SharedSetting, "1");
        return new LibrarySync(lib.Db, service, lib.Paths);
    }

    private static List<long> Faces(TestLibrary lib, long mediaId) =>
        new PeopleRepository(lib.Db).ReplaceDetections(mediaId,
            [new NewDetection(Analysis.DetectionKind.Face, 0, 0.1f, 0.2f, 0.3f, 0.4f, 0.9f, 0.9f, new float[16], null, null)]);

    [Fact]
    public async Task TwoComputersShareNamesBucketsAndWhoIsWho()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            foreach (var lib in new[] { a, b })
            {
                lib.AddPhoto("a.jpg", color: "red");
                lib.AddPhoto("b.jpg", color: "blue");
            }
            var sa = a.AddSource();
            var sb = b.AddSource();
            // One folder both see (as a folder in the cloud is): the same key, so the same keys of its photos.
            using (var c = b.Db.Open()) c.Execute("UPDATE source SET uid=@uid WHERE id=@Id", new { uid = Uid(a, "source", sa.Id), sb.Id });
            await a.ScanAsync(sa);
            await b.ScanAsync(sb);
            long Item(TestLibrary lib, string name) => lib.Repo.Query(new MediaFilter()).Single(i => i.FileName == name).Id;
            var faceA = Faces(a, Item(a, "a.jpg"))[0];
            var faceB = Faces(b, Item(b, "a.jpg"))[0];
            var syncA = await SharedAsync(a, cloudDir, ct);
            var syncB = await SharedAsync(b, cloudDir, ct);
            var peopleA = new PeopleRepository(a.Db);
            var peopleB = new PeopleRepository(b.Db);

            // Named on one computer: the other knows the person, who is on the face, and the bucket in its order.
            var eva = peopleA.CreatePerson("Eva");
            peopleA.Confirm([faceA], eva.Id);
            var bucketsA = new BucketService(a.Db, a.Repo);
            var book = bucketsA.Create("Book");
            bucketsA.Add(book.Id, [Item(a, "b.jpg"), Item(a, "a.jpg")]);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            var evaB = peopleB.FindPerson("Eva")!;
            var detB = peopleB.DetectionsOfMedia(Item(b, "a.jpg")).Single();
            Assert.Equal((evaB.Id, true), (detB.PersonId!.Value, detB.Confirmed));
            var bucketsB = new BucketService(b.Db, b.Repo);
            var bookB = bucketsB.Find("Book")!;
            Assert.Equal([Item(b, "b.jpg"), Item(b, "a.jpg")], b.Repo.Query(new MediaFilter { BucketId = bookB.Id }).Select(i => i.Id));

            // Corrected on the other one: "not Eva", and her new name, come back.
            peopleB.Reject([faceB], evaB.Id);
            peopleB.RenamePerson(evaB.Id, "Eva K.");
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            var detA = peopleA.DetectionsOfMedia(Item(a, "a.jpg")).Single();
            Assert.False(detA.Confirmed);
            Assert.Equal("Eva K.", peopleA.ListPersons().Single().Name);
            using (var c = a.Db.Open())
                Assert.Equal(1, c.ExecuteScalar<long>("SELECT COUNT(*) FROM rejection WHERE detection_id=@faceA AND person_id=@Id", new { faceA, eva.Id }));
            // A new analysis of the photo keeps the "not Eva" (it used to drop it).
            var again = Faces(a, Item(a, "a.jpg"))[0];
            using (var c = a.Db.Open())
                Assert.Equal(1, c.ExecuteScalar<long>("SELECT COUNT(*) FROM rejection WHERE detection_id=@again", new { again }));

            // Both rename at once: the later name counts on both.
            peopleA.RenamePerson(eva.Id, "Eva A");
            // Within one millisecond neither is later (the computer decides then): this one is clearly later.
            await Task.Delay(20, ct);
            peopleB.RenamePerson(evaB.Id, "Eva B");
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            Assert.Equal("Eva B", peopleA.ListPersons().Single().Name);
            Assert.Equal("Eva B", peopleB.ListPersons().Single().Name);

            // Said of a photo the other computer has not analyzed yet: it waits, and is there when it is analyzed.
            using (var c = b.Db.Open()) c.Execute("DELETE FROM detection WHERE media_id=@id", new { id = Item(b, "b.jpg") });
            var faceBb = Faces(a, Item(a, "b.jpg"))[0];
            peopleA.Confirm([faceBb], eva.Id);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            var later = Faces(b, Item(b, "b.jpg"))[0];
            Assert.Equal(evaB.Id, peopleB.DetectionsOfMedia(Item(b, "b.jpg")).Single(d => d.Id == later).PersonId);

            // A photo turned on one computer is turned on the other, and its people are looked for again there.
            a.Repo.SetRotation(Item(a, "a.jpg"), 90);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            Assert.Equal(90, b.Repo.Query(new MediaFilter()).Single(i => i.FileName == "a.jpg").Rotation);
            Assert.Equal(0, b.Repo.Query(new MediaFilter()).Single(i => i.FileName == "b.jpg").Rotation);
            using (var c = b.Db.Open())
                Assert.Equal(0, c.ExecuteScalar<int>("SELECT people_version FROM media WHERE id=@id", new { id = Item(b, "a.jpg") }));

            // Nothing is taken in twice, nothing is lost: one more round changes nothing.
            await syncB.RunAsync(ct);
            Assert.Null(syncB.LastError);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AComputerThatWasOffForWeeksCatchesUpAndShowsNewFoldersOnTheWay()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            var syncA = await SharedAsync(a, cloudDir, ct);
            var syncB = await SharedAsync(b, cloudDir, ct);
            new PeopleRepository(a.Db).CreatePerson("Eva");
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);

            // The other computer went on for weeks: more files of changes than come in one go, a new folder early among them.
            var journal = Path.GetDirectoryName(Directory.EnumerateFiles(cloudDir, "*.jsonl.gz", SearchOption.AllDirectories)
                .First(f => f.Replace('\\', '/').Contains($"/journal/{a.Db.Device.Id}/")))!;
            var eva = Uid(a, "person", new PeopleRepository(a.Db).FindPerson("Eva")!.Id);
            const int files = 260;
            void Write(int i)
            {
                var hlc = a.Db.Facts.Now();
                var lines = new List<string> { System.Text.Json.JsonSerializer.Serialize(new { O = Keys.Person(eva), F = "name", V = $"Eva {i}", H = hlc }) };
                if (i == 10)
                    lines.Add(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        O = Keys.Folder("f00d"), F = "def", V = new FolderDef("Ski", "mlxxxxxxxx:ski", FolderDef.Shared, null, null).ToJson(), H = hlc,
                    }));
                using var w = new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(journal, hlc + ".jsonl.gz")),
                    System.IO.Compression.CompressionLevel.Fastest));
                foreach (var line in lines) w.WriteLine(line);
            }
            for (var i = 1; i <= files; i++) Write(i);

            var events = new List<string>();
            syncB.FoldersArrived += () => events.Add(b.Repo.ListSources().Any(s => s.Name == "Ski") ? "shown" : "missing");
            syncB.FoldersChanged += () => events.Add("read");
            var steps = new List<LibrarySync.CatchUp>();
            syncB.StatusChanged += _ => { if (syncB.CatchingUp is { } c) steps.Add(c); };
            await syncB.RunAsync(ct);

            Assert.Null(syncB.LastError);
            // Shown while the rest is still coming, read once everything is here.
            Assert.Equal(["shown", "read"], events);
            Assert.Equal(new LibrarySync.CatchUp(0, files), steps[0]);
            Assert.Equal(steps.Select(s => s.Done).Order(), steps.Select(s => s.Done));
            Assert.True(steps.Count > 5);
            Assert.Null(syncB.CatchingUp);
            // Taken in the order they were made: the last name counts.
            Assert.Equal($"Eva {files}", new PeopleRepository(b.Db).ListPersons().Single().Name);
            Assert.Empty(Directory.EnumerateFileSystemEntries(b.Paths.CacheDir, "journal-in-*"));

            // Nothing comes twice, and the few changes of an ordinary minute are no catching up.
            steps.Clear();
            events.Clear();
            Write(files + 1);
            await syncB.RunAsync(ct);
            Assert.Empty(steps);
            Assert.Empty(events);
            Assert.Equal($"Eva {files + 1}", new PeopleRepository(b.Db).ListPersons().Single().Name);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(cloudDir, true);
        }
    }

    [Fact]
    public async Task EveryComputerSeesTheSameFilesOfAFolderInTheCloud()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            a.AddPhoto("2024/a.jpg", color: "red");
            a.AddPhoto("2024/b.jpg", color: "blue");
            var folder = a.AddSource();
            await a.ScanAsync(folder);
            var syncA = await SharedAsync(a, cloudDir, ct);
            var syncB = await SharedAsync(b, cloudDir, ct);
            var cloudA = new Cloud.CloudService(a.Paths, a.Db, a.Repo);
            var mirror = await cloudA.AddMirrorAsync(folder.Id, cloudA.BackupCloud!.Id, false, ct);
            // A photo read here but not backed up yet: the other computer must not see it (it could not open it).
            a.AddPhoto("2024/c.jpg", color: "green");
            await a.ScanAsync(folder);
            File.Move(Path.Combine(a.MediaDir, "2024/c.jpg"), Path.Combine(a.Root, "c.jpg"));
            await cloudA.MirrorAsync(mirror.Id, null, ct);
            File.Move(Path.Combine(a.Root, "c.jpg"), Path.Combine(a.MediaDir, "2024/c.jpg"));

            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            // The folder is there, from the cloud, only for looking; with its files as the first computer said them.
            var seen = b.Repo.ListSources().Single();
            Assert.Equal((SourceKinds.Cloud, true), (seen.Kind, seen.ReadOnly));
            Assert.True(Catalog.KnownFromOthers(b.Db, seen));
            Assert.Equal(["2024/a.jpg", "2024/b.jpg"], b.Repo.Query(new MediaFilter()).Select(i => i.RelPath).Order());
            var taken = b.Repo.Query(new MediaFilter()).Single(i => i.RelPath == "2024/a.jpg");
            var original = a.Repo.Query(new MediaFilter()).Single(i => i.RelPath == "2024/a.jpg");
            Assert.Equal((original.Size, original.TakenAt), (taken.Size, taken.TakenAt));

            // Backed up now, and one deleted: the other computer follows the cloud.
            File.Delete(Path.Combine(a.MediaDir, "2024/a.jpg"));
            await a.ScanAsync(folder);
            await cloudA.MirrorAsync(mirror.Id, null, ct);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            Assert.Equal(["2024/b.jpg", "2024/c.jpg"], b.Repo.Query(new MediaFilter()).Select(i => i.RelPath).Order());

            // Removed from the library on one computer: removed on every one (the files stay where they are).
            b.Repo.RemoveSource(seen.Id);
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            Assert.Empty(a.Repo.ListSources());
            Assert.True(File.Exists(Path.Combine(a.MediaDir, "2024/b.jpg")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ThumbnailsAndSearchDataAreMadeOnceForAllComputers()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            a.AddPhoto("a.jpg", color: "red");
            a.AddPhoto("b.jpg", color: "blue");
            var folder = a.AddSource();
            await a.ScanAsync(folder);
            var syncA = await SharedAsync(a, cloudDir, ct);
            var syncB = await SharedAsync(b, cloudDir, ct);
            var cloudA = new Cloud.CloudService(a.Paths, a.Db, a.Repo);
            await cloudA.MirrorAsync((await cloudA.AddMirrorAsync(folder.Id, cloudA.BackupCloud!.Id, false, ct)).Id, null, ct);

            // The first computer made the thumbnails and the search data.
            using var sceneA = new Vectors.FlatVectorIndex(a.Db, Path.Combine(a.Paths.VectorDir, "scene.vec"), "test-model", 4, () => { });
            using var sceneB = new Vectors.FlatVectorIndex(b.Db, Path.Combine(b.Paths.VectorDir, "scene.vec"), "test-model", 4, () => { });
            syncA.Content.Scene = sceneA;
            syncB.Content.Scene = sceneB;
            foreach (var item in a.Repo.Query(new MediaFilter()))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(a.Paths.ThumbPath(item.Id))!);
                File.WriteAllText(a.Paths.ThumbPath(item.Id), "thumb of " + item.FileName);
                a.Repo.SetThumbState(item.Id, ThumbStates.Ready);
                sceneA.Put(item.Id, [new Vectors.VectorRow(item.Id, 0, [1, 0, 0, item.Id])]);
                a.Repo.SetAnalysisVersion(item.Id, Indexer.AnalysisVersion);
            }
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);

            // The other one takes them, without the photos.
            Assert.True(await syncB.Content.TakeAsync(ct));
            await syncB.Content.TakeAsync(ct);
            foreach (var item in b.Repo.Query(new MediaFilter()))
            {
                Assert.Equal("thumb of " + item.FileName, File.ReadAllText(b.Paths.ThumbPath(item.Id)));
                var original = a.Repo.Query(new MediaFilter()).Single(i => i.RelPath == item.RelPath);
                Assert.Equal(original.Id, sceneB.RowsOf(item.Id).Single().Vector[3]);
            }
            using (var c = b.Db.Open())
                Assert.Equal(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM media WHERE thumb_state<>1 OR analysis_version<@v", new { v = Indexer.AnalysisVersion }));
            Assert.Empty(Directory.GetFiles(Path.Combine(b.Paths.CacheDir, "cloud"), "*", SearchOption.AllDirectories));
            // Stored once: the second computer gives nothing more.
            Assert.Equal(0, await syncB.Content.GiveAsync(ct));
            Assert.Equal(4, Directory.GetFiles(Path.Combine(cloudDir, ".medialens", "shared", "content"), "*", SearchOption.AllDirectories).Length);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task NotReadyIsNotCalledReady()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            var (syncA, syncB) = await OneFolderAsync(a, b, cloudDir, ct, "red", "blue");
            FindPeople(a, Item(a, "red.jpg").Id);
            syncA.Content.Claim([Item(a, "blue.jpg")]);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            syncB.Content.RetryAfter = TimeSpan.FromMilliseconds(200);
            using var indexer = new Indexer(b.Paths, b.Repo)
            {
                SharedContentBatch = syncB.Content.TakeAsync, SharedLeft = syncB.Content.Left, SharedAs = () => b.Db.Device.Id,
                AskAgain = TimeSpan.FromMilliseconds(500),
            };
            async Task SaysAsync(string start)
            {
                for (var i = 0; i < 300 && !(indexer.Status.Phase == IndexerPhase.Idle && indexer.Status.Message.StartsWith(start, StringComparison.Ordinal)); i++) await Task.Delay(100, ct);
                Assert.StartsWith(start, indexer.Status.Message);
            }

            // The cloud does not answer: what waits is said, and nothing is made up.
            var access = Path.Combine(b.Paths.DataDir, "rclone.conf");
            File.Move(access, access + ".away");
            indexer.Start(scanNow: false);
            await SaysAsync("Not complete yet: what the other computers made of 1 photo or video could not be fetched now");
            Assert.True(syncB.Content.Interrupted);
            // It answers again: fetched by itself. The other one is still being looked at on the first computer.
            File.Move(access + ".away", access, true);
            await SaysAsync("Not complete yet: the people of 1 photo or video are still to come from another computer");
            Assert.Equal(3, new PeopleRepository(b.Db).DetectionsOfMedia(Item(b, "red.jpg").Id).Count);
            // All of it is here: only now it is ready.
            FindPeople(a, Item(a, "blue.jpg").Id);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            await SaysAsync("Everything is ready");
            Assert.Equal(3, new PeopleRepository(b.Db).DetectionsOfMedia(Item(b, "blue.jpg").Id).Count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task TheExchangeGoesOnAfterAnyTrouble()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var sync = await SharedAsync(a, cloudDir, ct);
            // The library itself does not answer (not the cloud): said, and tried again.
            using (var c = a.Db.Open()) c.Execute("ALTER TABLE outbox RENAME TO outbox_away");
            sync.Start();
            for (var i = 0; i < 100 && sync.LastError == null; i++) await Task.Delay(100, ct);
            Assert.Contains("outbox", sync.LastError);
            using (var c = a.Db.Open()) c.Execute("ALTER TABLE outbox_away RENAME TO outbox");
            var before = sync.LastSync;
            sync.Wake();
            for (var i = 0; i < 300 && (sync.LastError != null || sync.LastSync == before); i++) await Task.Delay(100, ct);
            Assert.Null(sync.LastError);
            Assert.NotEqual(before, sync.LastSync);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    /// <summary>What an analysis of a video finds: two people, one with a face, each with a small picture and a path.</summary>
    private static List<long> FindPeople(TestLibrary lib, long mediaId)
    {
        float[] Look(int i) => Enumerable.Range(0, 16).Select(n => n == i ? 1f : 0f).ToArray();
        var ids = new PeopleRepository(lib.Db).ReplaceDetections(mediaId,
        [
            new NewDetection(Analysis.DetectionKind.Body, 0, 0.1f, 0.1f, 0.2f, 0.6f, 0.9f, 0.8f, Look(1), 1, null),
            new NewDetection(Analysis.DetectionKind.Face, 0, 0.15f, 0.12f, 0.05f, 0.1f, 0.8f, 0.7f, Look(2), 1, 0),
            new NewDetection(Analysis.DetectionKind.Body, 1000, 0.6f, 0.2f, 0.2f, 0.5f, 0.7f, 0.6f, Look(3), 2, null),
        ], [new NewTrackBox(1, 0, 0.1f, 0.1f, 0.2f, 0.6f), new NewTrackBox(1, 1000, 0.2f, 0.1f, 0.2f, 0.6f), new NewTrackBox(2, 1000, 0.6f, 0.2f, 0.2f, 0.5f)]);
        foreach (var id in ids)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lib.Paths.PeopleCropPath(id))!);
            File.WriteAllText(lib.Paths.PeopleCropPath(id), $"crop {id} of {mediaId}");
        }
        lib.Repo.SetPeopleVersion(mediaId, Indexer.PeopleVersion);
        return ids;
    }

    /// <summary>Two computers of one library with a folder both see: its files are known on both, with thumbnails.</summary>
    private static async Task<(LibrarySync A, LibrarySync B)> OneFolderAsync(TestLibrary a, TestLibrary b, string cloudDir, CancellationToken ct, params string[] colors)
    {
        // Something on the second computer first, so the same photo has another number there.
        b.AddPhoto("own/x.jpg", color: "black");
        await b.ScanAsync(b.AddSource());
        foreach (var color in colors) a.AddPhoto(color + ".jpg", color: color);
        var folder = a.AddSource();
        await a.ScanAsync(folder);
        var syncA = await SharedAsync(a, cloudDir, ct);
        var syncB = await SharedAsync(b, cloudDir, ct);
        var cloudA = new Cloud.CloudService(a.Paths, a.Db, a.Repo);
        await cloudA.MirrorAsync((await cloudA.AddMirrorAsync(folder.Id, cloudA.BackupCloud!.Id, false, ct)).Id, null, ct);
        await syncA.RunAsync(ct);
        await syncB.RunAsync(ct);
        foreach (var lib in new[] { a, b })
            foreach (var item in lib.Repo.Query(new MediaFilter())) lib.Repo.SetThumbState(item.Id, ThumbStates.Ready);
        return (syncA, syncB);
    }

    private static MediaItem Item(TestLibrary lib, string name) => lib.Repo.Query(new MediaFilter()).Single(i => i.FileName == name);

    private static List<string> LooksFor(TestLibrary lib) =>
        lib.Repo.PendingPeople(Indexer.PeopleVersion, 100, lib.Db.Device.Id).Select(i => i.FileName).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public async Task PeopleAreFoundOnceForAllComputersAndACorrectionIsEverywhere()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            var (syncA, syncB) = await OneFolderAsync(a, b, cloudDir, ct, "red", "blue", "green");
            Assert.Equal(["blue.jpg", "green.jpg", "red.jpg", "x.jpg"], LooksFor(b));

            // Found on the first computer: two people in one, nobody in another (that is known too), the third failed.
            var ids = FindPeople(a, Item(a, "red.jpg").Id);
            a.Repo.SetPeopleVersion(Item(a, "blue.jpg").Id, Indexer.PeopleVersion);
            a.Repo.SetPeopleVersion(Item(a, "green.jpg").Id, Indexer.PeopleVersion, failed: true);
            var peopleA = new PeopleRepository(a.Db);
            var peopleB = new PeopleRepository(b.Db);
            var eva = peopleA.CreatePerson("Eva");
            peopleA.Confirm([ids[1]], eva.Id);
            peopleA.Reject([ids[2]], eva.Id);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);

            // The other one does not look for them, it takes them. What failed there it tries itself.
            Assert.Equal(["green.jpg", "x.jpg"], LooksFor(b));
            var came = new List<long>();
            syncB.Content.PeopleTaken += came.AddRange;
            Assert.True(await syncB.Content.TakeAsync(ct));
            Assert.False(await syncB.Content.TakeAsync(ct));
            Assert.Equal(new[] { Item(b, "red.jpg").Id, Item(b, "blue.jpg").Id }.Order(), came.Order());
            Assert.Equal(["green.jpg", "x.jpg"], LooksFor(b));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(b.Paths.CacheDir, "cloud"), "*", SearchOption.AllDirectories));

            // Exactly what was found: the boxes, what they look like, who is one person, the paths, the small pictures.
            var red = Item(b, "red.jpg").Id;
            var (foundA, pathsA, _) = peopleA.FoundIn(Item(a, "red.jpg").Id);
            var (foundB, pathsB, idsB) = peopleB.FoundIn(red);
            Assert.Equal(foundA.Select(d => d with { Embedding = [] }), foundB.Select(d => d with { Embedding = [] }), (x, y) => x with { Embedding = y.Embedding } == y);
            Assert.Equal(foundA.Select(d => string.Join(' ', d.Embedding)), foundB.Select(d => string.Join(' ', d.Embedding)));
            Assert.Equal(pathsA, pathsB);
            Assert.Equal(ids.Select(id => File.ReadAllText(a.Paths.PeopleCropPath(id))), idsB.Select(id => File.ReadAllText(b.Paths.PeopleCropPath(id))));
            Assert.Empty(peopleB.DetectionsOfMedia(Item(b, "blue.jpg").Id));
            // With who it is, and who it is not.
            var evaB = peopleB.FindPerson("Eva")!;
            var face = peopleB.DetectionsOfMedia(red).Single(d => d.Id == idsB[1]);
            Assert.Equal((evaB.Id, true), (face.PersonId!.Value, face.Confirmed));
            Assert.Contains(evaB.Id, peopleB.Rejections()[idsB[2]]);

            // Corrected on the second computer: corrected on the first.
            var greta = peopleB.CreatePerson("Greta");
            peopleB.Reject([idsB[1]], evaB.Id);
            peopleB.Confirm([idsB[1]], greta.Id);
            peopleB.Confirm([idsB[2]], evaB.Id);
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            var fixedA = peopleA.DetectionsOfMedia(Item(a, "red.jpg").Id).ToDictionary(d => d.Id);
            Assert.Equal((peopleA.FindPerson("Greta")!.Id, true), (fixedA[ids[1]].PersonId!.Value, fixedA[ids[1]].Confirmed));
            Assert.Equal((eva.Id, true), (fixedA[ids[2]].PersonId!.Value, fixedA[ids[2]].Confirmed));

            // What failed on the first computer went on the second: the first takes it from there.
            FindPeople(b, Item(b, "green.jpg").Id);
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            Assert.True(await syncA.Content.TakeAsync(ct));
            Assert.Equal(3, peopleA.DetectionsOfMedia(Item(a, "green.jpg").Id).Count);

            // Turned: looked for again, once. The second computer gets the people of the turned picture.
            a.Repo.SetRotation(Item(a, "red.jpg").Id, 90);
            FindPeople(a, Item(a, "red.jpg").Id);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            Assert.Equal(["x.jpg"], LooksFor(b));
            Assert.True(await syncB.Content.TakeAsync(ct));
            Assert.Equal((90, Indexer.PeopleVersion), (Item(b, "red.jpg").Rotation, b.Repo.PeopleVersionOf(red)));
            Assert.Equal(peopleB.FindPerson("Greta")!.Id, peopleB.DetectionsOfMedia(red).Single(d => d.Kind == Analysis.DetectionKind.Face).PersonId);
            // Confirmed on one analysis, carried over to the next one (another moment, the same look): known everywhere too.
            var blueA = Item(a, "blue.jpg").Id;
            var look = Enumerable.Range(0, 16).Select(n => n == 5 ? 1f : 0f).ToArray();
            NewDetection At(int time, float x) => new(Analysis.DetectionKind.Face, time, x, 0.1f, 0.1f, 0.1f, 0.9f, 0.9f, look, null, null);
            using (var c = a.Db.Open()) c.Execute("DELETE FROM fact WHERE obj LIKE 'c:%' AND field LIKE 'people:%'");
            peopleA.Confirm(peopleA.ReplaceDetections(blueA, [At(0, 0.1f)]), eva.Id);
            Assert.True(peopleA.DetectionsOfMedia(blueA).Single().Confirmed);
            peopleA.ReplaceDetections(blueA, [At(5000, 0.7f)]);
            await syncA.RunAsync(ct);
            using (var c = b.Db.Open()) c.Execute("UPDATE media SET people_version=0 WHERE rel_path='blue.jpg'");
            peopleA.ListPersons();
            await syncB.RunAsync(ct);
            foreach (var id in peopleA.FoundIn(blueA).Ids) File.WriteAllText(a.Paths.PeopleCropPath(id), "crop");
            await new LibrarySync(a.Db, new Cloud.CloudService(a.Paths, a.Db, a.Repo), a.Paths).RunAsync(ct);
            await syncB.RunAsync(ct);
            await syncB.Content.TakeAsync(ct);
            var carried = peopleB.DetectionsOfMedia(Item(b, "blue.jpg").Id).Single();
            Assert.Equal((5000, evaB.Id, true), (carried.TimeMs, carried.PersonId!.Value, carried.Confirmed));
            // Stored once: nobody has anything more to give, and a folder only on one computer stays its own.
            FindPeople(b, Item(b, "x.jpg").Id);
            Assert.Equal((0, 0), (await syncA.Content.GiveAsync(ct), await syncB.Content.GiveAsync(ct)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task OnlyOneComputerLooksForThePeopleOfAPhoto()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            var (syncA, syncB) = await OneFolderAsync(a, b, cloudDir, ct, "red", "blue");
            var red = Item(a, "red.jpg");
            var blue = Item(a, "blue.jpg");

            // The first computer is looking for them now: the second leaves them to it, the first goes on.
            syncA.Content.Claim([red, blue]);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            Assert.Equal(["x.jpg"], LooksFor(b));
            Assert.Equal(["blue.jpg", "red.jpg"], LooksFor(a));
            Assert.True(b.Repo.PeopleFromAnother(Item(b, "red.jpg").Id, Indexer.PeopleVersion, b.Db.Device.Id));
            Assert.Equal((3L, 2L), (b.Repo.Pending(Indexer.AnalysisVersion, b.Db.Device.Id).People, b.Repo.Pending(Indexer.AnalysisVersion, b.Db.Device.Id).PeopleFromAnother));
            // Paused there before the second one: anybody may look for it.
            syncA.Content.Release([blue]);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            Assert.Equal(["blue.jpg", "x.jpg"], LooksFor(b));
            // Turned off for good in the middle: after a while the second one goes on.
            using (var c = b.Db.Open())
                c.Execute("UPDATE fact SET value=@past || substr(value, 14) WHERE field LIKE 'people-by:%' AND value IS NOT NULL",
                    new { past = SharedPeople.Time(DateTimeOffset.UtcNow.AddMinutes(-1)) });
            Assert.Equal(["blue.jpg", "red.jpg", "x.jpg"], LooksFor(b));

            // Given, but the file in the cloud is damaged: said so, and the computer that has them gives them again.
            FindPeople(a, red.Id);
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            var file = Directory.EnumerateFiles(cloudDir, "*.people", SearchOption.AllDirectories).Single();
            var whole = File.ReadAllBytes(file);
            File.WriteAllBytes(file, whole[..^10]);
            Assert.False(await syncB.Content.TakeAsync(ct));
            Assert.Empty(new PeopleRepository(b.Db).DetectionsOfMedia(Item(b, "red.jpg").Id));
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            await syncA.RunAsync(ct);
            Assert.Equal(whole, File.ReadAllBytes(file));
            await syncB.RunAsync(ct);
            Assert.True(await new LibrarySync(b.Db, new Cloud.CloudService(b.Paths, b.Db, b.Repo), b.Paths).Content.TakeAsync(ct));
            Assert.Equal(3, new PeopleRepository(b.Db).DetectionsOfMedia(Item(b, "red.jpg").Id).Count);

            // A library copied from another computer has the people but not their pictures: it does not give them.
            var idsA = FindPeople(a, blue.Id);
            foreach (var id in idsA) File.Delete(a.Paths.PeopleCropPath(id));
            Assert.Equal(0, await syncA.Content.GiveAsync(ct));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AChangedPhotoIsLookedAtAgain()
    {
        using var lib = new TestLibrary();
        lib.AddPhoto("a.jpg", color: "red");
        lib.AddPhoto("b.jpg", color: "blue");
        var source = lib.AddSource();
        await lib.ScanAsync(source);
        foreach (var item in lib.Repo.Query(new MediaFilter())) lib.Repo.SetPeopleVersion(item.Id, Indexer.PeopleVersion);
        // Another picture under the same name; the other one only touched.
        lib.AddPhoto("a.jpg", width: 200, color: "green");
        File.SetLastWriteTimeUtc(Path.Combine(lib.MediaDir, "a.jpg"), DateTime.UtcNow.AddMinutes(5));
        File.SetLastWriteTimeUtc(Path.Combine(lib.MediaDir, "b.jpg"), DateTime.UtcNow.AddMinutes(5));
        await lib.ScanAsync(source);
        Assert.Equal((0, Indexer.PeopleVersion), (lib.Repo.PeopleVersionOf(Item(lib, "a.jpg").Id), lib.Repo.PeopleVersionOf(Item(lib, "b.jpg").Id)));
    }

    [Fact]
    public async Task AComputerJoinsTheSharedLibraryAndKeepsItsOwnWork()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            using var b = new TestLibrary();
            // The first computer: a folder backed up to the cloud, one only on its disk, a name, a bucket.
            a.AddPhoto("shared/a.jpg", color: "red");
            a.AddPhoto("shared/b.jpg", color: "blue");
            a.AddPhoto("private/p.jpg", color: "yellow");
            var shared = a.Repo.AddSource(SourceKinds.Local, Path.Combine(a.MediaDir, "shared"), "Shared");
            var mine = a.Repo.AddSource(SourceKinds.Local, Path.Combine(a.MediaDir, "private"), "Mine");
            await new LibraryScanner(a.Repo).ScanAsync(shared, null, ct);
            await new LibraryScanner(a.Repo).ScanAsync(mine, null, ct);
            var syncA = await SharedAsync(a, cloudDir, ct);
            a.Db.SetSetting(LibrarySync.SharedSetting, null);
            var cloudA = new Cloud.CloudService(a.Paths, a.Db, a.Repo);
            await cloudA.MirrorAsync((await cloudA.AddMirrorAsync(shared.Id, cloudA.BackupCloud!.Id, false, ct)).Id, null, ct);
            var photoA = a.Repo.Query(new MediaFilter()).Single(i => i.FileName == "a.jpg");
            var peopleA = new PeopleRepository(a.Db);
            peopleA.Confirm([Faces(a, photoA.Id)[0]], peopleA.CreatePerson("Eva").Id);
            foreach (var item in a.Repo.Query(new MediaFilter()))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(a.Paths.ThumbPath(item.Id))!);
                File.WriteAllText(a.Paths.ThumbPath(item.Id), "thumb of " + item.FileName);
                a.Repo.SetThumbState(item.Id, ThumbStates.Ready);
            }

            // The second computer has a library of its own: a folder on its disk, analyzed and named.
            b.AddPhoto("own/o.jpg", color: "green");
            var own = b.Repo.AddSource(SourceKinds.Local, Path.Combine(b.MediaDir, "own"), "Own");
            await new LibraryScanner(b.Repo).ScanAsync(own, null, ct);
            var photoB = b.Repo.Query(new MediaFilter()).Single();
            var peopleB = new PeopleRepository(b.Db);
            var otaFace = Faces(b, photoB.Id)[0];
            peopleB.Confirm([otaFace], peopleB.CreatePerson("Ota").Id);
            Directory.CreateDirectory(Path.GetDirectoryName(b.Paths.ThumbPath(photoB.Id))!);
            File.WriteAllText(b.Paths.ThumbPath(photoB.Id), "thumb of o.jpg");
            b.Repo.SetThumbState(photoB.Id, ThumbStates.Ready);
            Directory.CreateDirectory(Path.GetDirectoryName(b.Paths.PeopleCropPath(otaFace))!);
            File.WriteAllText(b.Paths.PeopleCropPath(otaFace), "crop of Ota");

            // The first one shares its library; it gives its thumbnails.
            Assert.False(await syncA.SharedLibraryExistsAsync(ct));
            await syncA.ShareAsync(null, ct);
            Assert.True(await syncA.SharedLibraryExistsAsync(ct));
            await syncA.RunAsync(ct);

            // The second joins it with the recovery string.
            var recovery = RecoveryString.Parse(await cloudA.RecoveryStringAsync(cloudA.BackupCloud!, ct))!;
            var restore = new Cloud.LibraryRestore(b.Paths);
            var found = await restore.FindAsync(recovery, ct);
            Assert.True(found[0].Shared);
            await restore.DownloadAsync(recovery, found[0], thumbnails: false, null, ct);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Assert.True(Cloud.LibraryRestore.ApplyPending(b.Paths));
            var db = new Data.Database(b.Paths.DbPath);
            // Another computer: the first one's folders are not on its disk.
            var away = a.MediaDir + "-elsewhere";
            Directory.Move(a.MediaDir, away);
            try
            {
                Cloud.LibraryRestore.AdaptToThisComputer(b.Paths, db);
            }
            finally
            {
                Directory.Move(away, a.MediaDir);
            }
            var repo = new MediaRepository(db);

            // The shared folder from the cloud, the first computer's own folder not at all, its own folder with all its work.
            var sources = repo.ListSources().ToDictionary(s => s.Name);
            Assert.Equal(["Own", "Shared"], sources.Keys.Order());
            Assert.Equal((SourceKinds.Cloud, true), (sources["Shared"].Kind, sources["Shared"].ReadOnly));
            var people = new PeopleRepository(db);
            var ownPhoto = repo.Query(new MediaFilter { SourceId = sources["Own"].Id }).Single();
            var ownFace = people.DetectionsOfMedia(ownPhoto.Id).Single();
            Assert.Equal(("Ota", true), (people.ListPersons().Single(p => p.Id == ownFace.PersonId).Name, ownFace.Confirmed));
            Assert.Equal("thumb of o.jpg", File.ReadAllText(b.Paths.ThumbPath(ownPhoto.Id)));
            Assert.Equal("crop of Ota", File.ReadAllText(b.Paths.PeopleCropPath(ownFace.Id)));
            var restored = Cloud.LibraryRestore.LastRestored(db)!;
            Assert.Equal((true, 1), (restored.Shared, restored.OwnFolders));
            // Eva is known with her photo; the photos come with their thumbnails from the shared content.
            var sharedPhoto = repo.Query(new MediaFilter()).Single(i => i.FileName == "a.jpg");
            Assert.Equal("Eva", people.ListPersons().Single(p => p.Id == people.DetectionsOfMedia(sharedPhoto.Id).Single().PersonId).Name);
            var cloudB = new Cloud.CloudService(b.Paths, db, repo);
            var syncB = new LibrarySync(db, cloudB, b.Paths);
            Assert.True(syncB.Enabled);
            // The changes made after the summary (the thumbnails given) come in with the first round.
            await syncB.RunAsync(ct);
            Assert.True(await syncB.Content.TakeAsync(ct));
            Assert.Equal("thumb of a.jpg", File.ReadAllText(b.Paths.ThumbPath(sharedPhoto.Id)));

            // From now on they share: Ota (named on the second one) reaches the first, a new name of Eva the second.
            await syncB.RunAsync(ct);
            await syncA.RunAsync(ct);
            Assert.Contains("Ota", peopleA.ListPersons().Select(p => p.Name));
            peopleA.RenamePerson(peopleA.FindPerson("Eva")!.Id, "Eva K.");
            await syncA.RunAsync(ct);
            await syncB.RunAsync(ct);
            Assert.Contains("Eva K.", people.ListPersons().Select(p => p.Name));
            Assert.Null(syncB.LastError);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task TheBackupOfEachComputerFromBeforeGoesOnceTheLibraryIsShared()
    {
        Assert.SkipUnless(Cloud.Rclone.IsAvailable, "rclone is not installed");
        var ct = TestContext.Current.CancellationToken;
        var cloudDir = Path.Combine(Path.GetTempPath(), "momentfinder-shared-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cloudDir);
        try
        {
            using var a = new TestLibrary();
            a.AddPhoto("a.jpg");
            await a.ScanAsync(a.AddSource());
            var sync = await SharedAsync(a, cloudDir, ct);
            a.Db.SetSetting(LibrarySync.SharedSetting, null);
            var cloud = new Cloud.CloudService(a.Paths, a.Db, a.Repo);
            await cloud.Backup.RunAsync(cloud.BackupCloud!, full: true, null, ct);
            var own = Path.Combine(cloudDir, ".medialens", cloud.Device.Folder);
            Assert.True(File.Exists(Path.Combine(own, "library.db")));
            await sync.ShareAsync(null, ct);
            using var scene = new Vectors.FlatVectorIndex(a.Db, Path.Combine(a.Paths.VectorDir, "scene.vec"), "test-model", 4, () => { });
            sync.Content.Scene = scene;

            // Kept for a few days, in case.
            await sync.RunAsync(ct);
            Assert.True(Directory.Exists(own));
            sync.KeepOwnBackup = TimeSpan.Zero;
            await sync.RunAsync(ct);
            Assert.False(Directory.Exists(own));
            Assert.Null(sync.LastError);
            Assert.True(await sync.SharedLibraryExistsAsync(ct));

            // Of the summaries the newest two stay.
            for (var i = 0; i < 3; i++)
            {
                a.Db.SetSetting("snapshot_at", "0");
                await Task.Delay(5, ct);
                await sync.RunAsync(ct);
            }
            Assert.Equal(2, (await LibrarySync.SnapshotsAsync(cloud.Rclone, cloud.BackupRoot(cloud.BackupCloud!), ct)).Count);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(cloudDir, true); } catch (IOException) { }
        }
    }
}
