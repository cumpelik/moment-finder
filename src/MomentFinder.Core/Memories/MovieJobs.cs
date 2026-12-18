using System.Text.Json;
using Dapper;
using MomentFinder.Data;
using MomentFinder.Library;
using MomentFinder.People;

namespace MomentFinder.Memories;

/// <summary>A movie the user asked for: what it is made of, where it goes, and how far it is.</summary>
public sealed class MovieJob
{
    public long Id { get; init; }
    public string Title { get; init; } = "";
    public string Spec { get; init; } = "";
    public string OutFile { get; init; } = "";
    /// <summary>Where its pieces are kept while it is made (and its title picture from the start).</summary>
    public string WorkDir { get; init; } = "";
    public string State { get; init; } = "";
    public long CreatedAt { get; init; }
    public long? FinishedAt { get; init; }
    /// <summary>Steps done of Total (a step is a shot); 0 of 0 while the files are got ready.</summary>
    public int Done { get; init; }
    public int Total { get; init; }
    /// <summary>What it does now, why it failed, or what was left out of the finished movie.</summary>
    public string? Message { get; init; }

    public bool IsOpen => State is MovieStates.Waiting or MovieStates.Running;
}

public static class MovieStates
{
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Done = "done";
    /// <summary>It cannot be made as things are; Message says why. The user can try again.</summary>
    public const string Failed = "failed";
    public const string Stopped = "stopped";
}

/// <summary>
/// The movies the user asks for (Make a video on the page Memories): each is a job in the library, rendered in the
/// background one after another. A break (the application closed, a pause) goes on with the shots already
/// rendered; a movie that cannot be made says why and waits for Try again. The job keeps the shots as they were
/// chosen, so the movie is what was on the page when it was asked for.
/// </summary>
public sealed class MovieJobs : IDisposable
{
    private readonly AppPaths _paths;
    private readonly Database _db;
    private readonly MovieRenderer _renderer;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly HashSet<long> _stopRequested = [];
    private Task? _loop;
    private long? _runningId;
    private CancellationTokenSource? _running;
    private volatile bool _paused;

    /// <summary>A job was added, changed its state or its progress, or went away; raised on a background thread.</summary>
    public event Action? Changed;

    /// <summary>Where finished movies go for the history (null: not kept).</summary>
    public ActivityLog? Log { get; set; }

    public MovieJobs(AppPaths paths, Database db, MovieRenderer renderer)
    {
        _paths = paths;
        _db = db;
        _renderer = renderer;
    }

    /// <summary>
    /// A new place for the pieces of a movie while it is made. What belongs to the movie from the start (its title
    /// picture) is put there before the job is added with it.
    /// </summary>
    public string NewWorkDir()
    {
        var dir = Path.Combine(_paths.CacheDir, "movies", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public long Add(string title, MovieSpec spec, string outFile, string? workDir = null)
    {
        long id;
        using (var c = _db.Open())
            id = c.ExecuteScalar<long>("""
                INSERT INTO movie_job(title, spec, out_file, work_dir, state, created_at) VALUES(@title, @spec, @outFile, @workDir, @state, @now) RETURNING id
                """, new { title, spec = JsonSerializer.Serialize(spec), outFile, workDir = workDir ?? NewWorkDir(), state = MovieStates.Waiting, now = Now() });
        Changed?.Invoke();
        _wake.Release();
        return id;
    }

    public List<MovieJob> List()
    {
        using var c = _db.Open();
        return c.Query<MovieJob>($"SELECT {Columns} FROM movie_job ORDER BY id DESC").ToList();
    }

    public MovieJob? Get(long id)
    {
        using var c = _db.Open();
        return c.QueryFirstOrDefault<MovieJob>($"SELECT {Columns} FROM movie_job WHERE id=@id", new { id });
    }

    private const string Columns =
        "id, title, spec, out_file AS OutFile, work_dir AS WorkDir, state, created_at AS CreatedAt, finished_at AS FinishedAt, done, total, message";

    /// <summary>Stops a movie: now when it is being made. The shots rendered so far stay for Try again.</summary>
    public void Stop(long id)
    {
        lock (_gate)
        {
            if (_runningId == id)
            {
                _stopRequested.Add(id);
                _running?.Cancel();
                return;
            }
        }
        Execute("UPDATE movie_job SET state=@state, finished_at=@now WHERE id=@id AND state=@waiting",
            new { id, state = MovieStates.Stopped, now = Now(), waiting = MovieStates.Waiting });
        Changed?.Invoke();
    }

    /// <summary>A movie that stopped or failed is made again, from the shots it has already.</summary>
    public void Retry(long id)
    {
        Execute("UPDATE movie_job SET state=@state, finished_at=NULL, message=NULL WHERE id=@id AND state<>@running",
            new { id, state = MovieStates.Waiting, running = MovieStates.Running });
        Changed?.Invoke();
        _wake.Release();
    }

    /// <summary>Takes a movie that is not being made off the list (the file of a finished one stays).</summary>
    public void Remove(long id)
    {
        if (Get(id) is not { State: not MovieStates.Running } job) return;
        Execute("DELETE FROM movie_job WHERE id=@id AND state<>@running", new { id, running = MovieStates.Running });
        try
        {
            if (job.WorkDir.Length > 0 && Directory.Exists(job.WorkDir)) Directory.Delete(job.WorkDir, true);
        }
        catch (IOException)
        {
            // Pieces left in the cache; they are small.
        }
        Changed?.Invoke();
    }

    private void Execute(string sql, object? args = null)
    {
        using var c = _db.Open();
        c.Execute(sql, args);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ---- the background work ----

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    /// <summary>No movie is made while paused: the one being made stops at once and goes on after the pause.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (value)
                lock (_gate)
                    _running?.Cancel();
            else _wake.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>A movie is being made right now.</summary>
    public bool IsWorking
    {
        get { lock (_gate) return _runningId != null; }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // Being made when the application ended: they go on.
        Execute("UPDATE movie_job SET state=@waiting WHERE state=@running", new { waiting = MovieStates.Waiting, running = MovieStates.Running });
        // Done long ago: off the list by themselves.
        Execute("DELETE FROM movie_job WHERE state=@done AND finished_at<@before",
            new { done = MovieStates.Done, before = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds() });
        ClearLeftovers();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                long? next;
                using (var c = _db.Open())
                    next = c.ExecuteScalar<long?>("SELECT MIN(id) FROM movie_job WHERE state=@waiting", new { waiting = MovieStates.Waiting });
                if (_paused || next is not { } id)
                {
                    await _wake.WaitAsync(TimeSpan.FromSeconds(30), ct);
                    continue;
                }
                await RunAsync(id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                // The library is busy or being replaced: looked at again in a while.
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ContinueWith(_ => { }, CancellationToken.None);
            }
        }
    }

    /// <summary>The pieces of movies that are on no list any more (taken off it, or the application ended before one was added).</summary>
    private void ClearLeftovers()
    {
        try
        {
            var root = Path.Combine(_paths.CacheDir, "movies");
            if (!Directory.Exists(root)) return;
            var kept = List().Select(j => j.WorkDir).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.GetDirectories(root))
                if (!kept.Contains(dir) && Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddHours(-1))
                    Directory.Delete(dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the next start.
        }
    }

    /// <summary>Makes one movie until it is done, stopped or cannot be made (the loop does this; the command line and the tests call it).</summary>
    public async Task RunAsync(long id, CancellationToken ct, IProgress<MovieProgress>? watch = null)
    {
        if (Get(id) is not { IsOpen: true } job) return;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            _runningId = id;
            _running = run;
        }
        Execute("UPDATE movie_job SET state=@state, message=NULL WHERE id=@id", new { id, state = MovieStates.Running });
        Changed?.Invoke();
        var started = DateTimeOffset.UtcNow;
        string state;
        string? message;
        var lastSaid = DateTime.MinValue;
        // Each step is written down (a restart shows where it was), a line of text not more often than twice a second.
        var progress = new Report(p =>
        {
            watch?.Report(p);
            if (p.Total == 0 && DateTime.UtcNow - lastSaid < TimeSpan.FromMilliseconds(500)) return;
            lastSaid = DateTime.UtcNow;
            try
            {
                Execute("UPDATE movie_job SET done=@Done, total=@Total, message=@Text WHERE id=@id AND state=@running",
                    new { p.Done, p.Total, p.Text, id, running = MovieStates.Running });
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                // The library is busy: the next step says it.
            }
            Changed?.Invoke();
        });
        try
        {
            var spec = JsonSerializer.Deserialize<MovieSpec>(job.Spec) ?? throw new MovieException("What the video is made of cannot be read.");
            var result = await _renderer.RenderAsync(spec, job.OutFile, job.WorkDir.Length > 0 ? job.WorkDir : NewWorkDir(), progress, run.Token);
            state = MovieStates.Done;
            message = result.LeftOut.Count == 0 ? null
                : $"{(result.LeftOut.Count == 1 ? "1 shot was" : $"{result.LeftOut.Count} shots were")} left out: {string.Join(", ", result.LeftOut.Take(5))}" +
                  (result.LeftOut.Count > 5 ? ", ..." : "");
        }
        catch (OperationCanceledException)
        {
            bool stopped;
            lock (_gate) stopped = _stopRequested.Remove(id);
            // Stopped by the user; or paused, or the application ends: then it goes on later.
            state = stopped ? MovieStates.Stopped : MovieStates.Waiting;
            message = null;
        }
        catch (Exception e) when (e is MovieException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            state = MovieStates.Failed;
            message = e.Message;
        }
        finally
        {
            lock (_gate)
            {
                _runningId = null;
                _running = null;
            }
        }
        Execute("UPDATE movie_job SET state=@state, message=@message, finished_at=@finished WHERE id=@id",
            new { id, state, message, finished = state == MovieStates.Waiting ? (long?)null : Now() });
        if (state is MovieStates.Done or MovieStates.Failed)
            Log?.Add(WorkStage.Movies, state == MovieStates.Done
                    ? $"Made the video {Path.GetFileName(job.OutFile)}" + (message != null ? $" ({message})" : "")
                    : $"The video {Path.GetFileName(job.OutFile)} could not be made: {message}",
                started, DateTimeOffset.UtcNow - started, 1, state == MovieStates.Failed);
        Changed?.Invoke();
    }

    /// <summary>Progress said on the thread that reports it (Progress of T posts to another one and loses the order).</summary>
    private sealed class Report(Action<MovieProgress> say) : IProgress<MovieProgress>
    {
        void IProgress<MovieProgress>.Report(MovieProgress value) => say(value);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
    }
}
