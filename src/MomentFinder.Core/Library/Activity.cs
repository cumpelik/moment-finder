using Dapper;
using MomentFinder.Data;

namespace MomentFinder.Library;

/// <summary>
/// The kinds of background work. The indexer's steps come in the order it does them (each one only when the ones
/// before it have nothing left); the cloud's work runs beside them.
/// </summary>
public enum WorkStage
{
    None,
    /// <summary>Thumbnails and search data another computer of the shared library made already.</summary>
    Shared,
    Reading,
    Thumbnails,
    Search,
    People,
    /// <summary>Who is who: the whole library matched to the people the user named.</summary>
    Matching,
    Videos360,
    /// <summary>Folders prepared for watching: their photos and videos brought here before they are played.</summary>
    Prepare,
    CloudJobs,
    Backups,
    Sync,
    /// <summary>Movies made of the shots of Memories.</summary>
    Movies,
}

/// <summary>Something the background work did, as the history shows it.</summary>
public sealed class ActivityEntry
{
    public long Id { get; init; }
    public string Stage { get; init; } = "";
    /// <summary>What was done, in words, with its numbers.</summary>
    public string Title { get; init; } = "";
    public long StartedAt { get; init; }
    public long EndedAt { get; init; }
    /// <summary>The time it really worked (a step interrupted by others counts only its own time).</summary>
    public long Seconds { get; init; }
    public long Items { get; init; }
    /// <summary>It did not go, or not all of it.</summary>
    public bool Problem { get; init; }
}

/// <summary>
/// The history of the background work of this computer: kept in the library (the newest few hundred), so what
/// happened overnight is still there after a restart. Not part of the library the other computers get.
/// </summary>
public sealed class ActivityLog(Database db)
{
    public const int Kept = 500;

    /// <summary>Something was added; raised on the thread that added it.</summary>
    public event Action? Added;

    public void Add(WorkStage stage, string title, DateTimeOffset started, TimeSpan worked, long items = 0, bool problem = false)
    {
        try
        {
            using var c = db.Open();
            c.Execute("""
                INSERT INTO activity(stage, title, started_at, ended_at, seconds, items, problem)
                VALUES(@stage, @title, @started, @ended, @seconds, @items, @problem);
                DELETE FROM activity WHERE id <= (SELECT id FROM activity ORDER BY id DESC LIMIT 1 OFFSET @kept);
                """, new
            {
                stage = stage.ToString(), title, started = started.ToUnixTimeMilliseconds(), ended = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                seconds = (long)worked.TotalSeconds, items, problem = problem ? 1 : 0, kept = Kept,
            });
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // The library is busy or closing: the history misses one line, the work itself goes on.
            return;
        }
        Added?.Invoke();
    }

    /// <summary>The newest first.</summary>
    public List<ActivityEntry> Recent(int limit)
    {
        using var c = db.Open();
        return c.Query<ActivityEntry>(
            "SELECT id, stage, title, started_at AS StartedAt, ended_at AS EndedAt, seconds, items, problem FROM activity ORDER BY id DESC LIMIT @limit",
            new { limit }).ToList();
    }

    /// <summary>How long one item of this step took the last times it ran long enough to tell; null: not known yet.</summary>
    public double? SecondsPerItem(WorkStage stage)
    {
        using var c = db.Open();
        var runs = c.Query<(long Seconds, long Items)>(
            "SELECT seconds, items FROM activity WHERE stage=@stage AND problem=0 AND items>=20 AND seconds>=30 ORDER BY id DESC LIMIT 3",
            new { stage = stage.ToString() }).ToList();
        return runs.Count == 0 ? null : (double)runs.Sum(r => r.Seconds) / runs.Sum(r => r.Items);
    }
}

/// <summary>
/// The indexer's steps as runs for the history: a step's run ends when it has not worked for two minutes (another
/// step took over for good) or when everything is done. A step that briefly gives way to another (the people
/// matched between the batches) stays one run, with only its own time counted.
/// </summary>
internal sealed class StageRuns(ActivityLog log)
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);

    private sealed class Run
    {
        public DateTimeOffset Started;
        public DateTimeOffset LastSeen;
        public TimeSpan Worked;
        public int? FirstDone;
        public int LastDone;
    }

    private readonly Dictionary<WorkStage, Run> _open = [];
    private WorkStage _current;
    private DateTimeOffset _since;

    /// <summary>The indexer said what it does now (None: nothing, everything is done or paused).</summary>
    public void Seen(WorkStage stage, int done, int total)
    {
        List<(WorkStage, Run)> ended;
        lock (_open)
        {
            var now = DateTimeOffset.UtcNow;
            if (_current != WorkStage.None && _open.TryGetValue(_current, out var current))
            {
                current.Worked += now - _since;
                current.LastSeen = now;
            }
            // Reading is written per folder by the indexer itself (with what was found).
            _current = stage is WorkStage.Reading ? WorkStage.None : stage;
            _since = now;
            if (_current != WorkStage.None)
            {
                if (!_open.TryGetValue(_current, out var run)) _open[_current] = run = new Run { Started = now };
                run.LastSeen = now;
                if (total > 0)
                {
                    // The count is said after each item: the first one said was already one done in this run.
                    run.FirstDone ??= Math.Max(0, done - 1);
                    run.LastDone = Math.Max(run.LastDone, done);
                }
            }
            ended = _open.Where(kv => _current == WorkStage.None || kv.Key != _current && now - kv.Value.LastSeen > Quiet)
                .Select(kv => (kv.Key, kv.Value)).ToList();
            foreach (var (s, _) in ended) _open.Remove(s);
        }
        foreach (var (s, run) in ended) Write(s, run);
    }

    private void Write(WorkStage stage, Run run)
    {
        var items = run.FirstDone is { } first ? Math.Max(0, run.LastDone - first) : 0;
        // A few items in a few seconds (a new photo, a start that was paused at once) are not worth a line.
        if (items < 10 && run.Worked < TimeSpan.FromSeconds(10)) return;
        var what = items == 1 ? "1 photo or video" : $"{items:N0} photos and videos";
        var title = stage switch
        {
            WorkStage.Shared => items > 0 ? $"Took thumbnails and search data of {what} from the other computers" : "Took what the other computers made",
            WorkStage.Thumbnails => items > 0 ? $"Made thumbnails of {what}" : "Took thumbnails of files known already",
            WorkStage.Search => $"Learned what is in {what}, for the search",
            WorkStage.People => $"Looked for people in {what}",
            WorkStage.Matching => "Worked out who is who",
            WorkStage.Prepare => $"Prepared {what} for watching",
            WorkStage.Videos360 => items == 1 ? "Prepared 1 360 video for smooth playing" : $"Prepared {items:N0} 360 videos for smooth playing",
            _ => stage.ToString(),
        };
        log.Add(stage, title, run.Started, run.Worked, items);
    }
}
