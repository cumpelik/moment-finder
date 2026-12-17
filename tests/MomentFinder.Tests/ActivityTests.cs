using MomentFinder.Library;

namespace MomentFinder.Tests;

public class ActivityTests
{
    [Fact]
    public void LogKeepsTheNewestAndKnowsHowLongAnItemTakes()
    {
        using var lib = new TestLibrary();
        var log = new ActivityLog(lib.Db);
        Assert.Null(log.SecondsPerItem(WorkStage.Thumbnails));

        log.Add(WorkStage.Thumbnails, "Made thumbnails of 100 photos and videos", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(50), 100);
        log.Add(WorkStage.Thumbnails, "Too short to tell", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(2), 5);
        log.Add(WorkStage.Search, "It did not go", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(60), 100, problem: true);
        Assert.Equal(0.5, log.SecondsPerItem(WorkStage.Thumbnails));
        Assert.Null(log.SecondsPerItem(WorkStage.Search));

        for (var i = 0; i < ActivityLog.Kept + 10; i++) log.Add(WorkStage.Sync, $"Took in {i} changes", DateTimeOffset.UtcNow, TimeSpan.Zero);
        var recent = log.Recent(1000);
        Assert.Equal(ActivityLog.Kept, recent.Count);
        Assert.Equal($"Took in {ActivityLog.Kept + 9} changes", recent[0].Title);
    }

    [Fact]
    public async Task APausedStepWaitsAndTheHistorySaysWhatWasDone()
    {
        using var lib = new TestLibrary();
        // More than a few: a run of a few items in a few seconds is not worth a line in the history.
        for (var i = 0; i < 12; i++) lib.AddPhoto(i < 8 ? $"2024/p{i}.jpg" : $"2025/ski/p{i}.jpg");
        lib.AddSource();
        var log = new ActivityLog(lib.Db);
        using var indexer = new Indexer(lib.Paths, lib.Repo) { Log = log };

        // Thumbnails held back: the folder is read, the thumbnails wait.
        indexer.Pause(WorkStage.Thumbnails, true);
        await RunUntilReadyAsync(indexer, () => indexer.Start(scanNow: true));
        Assert.Equal(12, lib.Repo.Pending(Indexer.AnalysisVersion).Thumbnails);
        // Where they wait, per folder.
        var folders = lib.Repo.PendingFolders(Indexer.AnalysisVersion).ToDictionary(f => f.Place, f => f.Thumbnails);
        Assert.Equal(8, folders["test / 2024"]);
        Assert.Equal(4, folders["test / 2025 / ski"]);
        Assert.Contains(log.Recent(10), e => e.Stage == nameof(WorkStage.Reading) && e.Title == "Read test: 12 new" && e.Items == 12);
        Assert.StartsWith("Everything else is ready", indexer.Status.Message);

        await RunUntilReadyAsync(indexer, () => indexer.Pause(WorkStage.Thumbnails, false));
        Assert.Equal(0, lib.Repo.Pending(Indexer.AnalysisVersion).Thumbnails);
        Assert.Contains(log.Recent(10), e => e.Stage == nameof(WorkStage.Thumbnails) && e.Title == "Made thumbnails of 12 photos and videos");
    }

    /// <summary>Does what is asked and waits until the indexer has nothing left to do.</summary>
    private static async Task RunUntilReadyAsync(Indexer indexer, Action start)
    {
        var ready = new TaskCompletionSource();
        var busy = false;
        void OnStatus(IndexerStatus st)
        {
            if (st.Phase != IndexerPhase.Idle) busy = true;
            else if (busy && st.Message.Contains("ready")) ready.TrySetResult();
        }
        indexer.StatusChanged += OnStatus;
        try
        {
            start();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            indexer.StatusChanged -= OnStatus;
        }
    }
}
