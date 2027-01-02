using System.Collections.Concurrent;

namespace MomentFinder;

/// <summary>
/// Where the heavy work nobody waits for runs (the analysis of the library, matching who is who): on a few threads
/// of its own, below the priority of everything the user sees. On the shared thread pool at the normal priority it
/// took the pool's threads and the processor from the window: a clicked folder showed its photos seconds later, a
/// video could not be paused (its commands waited for a free thread) and its picture fell behind.
/// A flow of work says once that it is background work (Mark, at the start of its loop); every piece of processor
/// work started from it with Run then goes to the quiet threads, and so do the Parallel loops inside such a piece.
/// The same code called for something the user waits for (a thumbnail of a tile on screen) runs as before.
/// </summary>
public static class BackgroundWork
{
    private static readonly AsyncLocal<bool> Marked = new();
    private static readonly QuietScheduler Quiet = new(Math.Max(2, Environment.ProcessorCount - 2));

    /// <summary>From here on, this flow (the method, what it calls and starts) is work nobody waits for.</summary>
    public static void Mark() => Marked.Value = true;

    /// <summary>From here on, this flow is work the user waits for, whoever started it.</summary>
    public static void Waited() => Marked.Value = false;

    /// <summary>The quiet threads, for a Parallel loop that must run there from anywhere (ParallelOptions.TaskScheduler).</summary>
    public static TaskScheduler Scheduler => Quiet;

    /// <summary>Like Task.Run; in a flow marked as background work on the quiet threads.</summary>
    public static Task<T> Run<T>(Func<T> work, CancellationToken ct = default) => Marked.Value ? RunQuiet(work, ct) : Task.Run(work, ct);

    /// <inheritdoc cref="Run{T}(Func{T}, CancellationToken)"/>
    public static Task Run(Action work, CancellationToken ct = default) => Marked.Value ? RunQuiet(work, ct) : Task.Run(work, ct);

    /// <summary>On the quiet threads, whoever asks.</summary>
    public static Task<T> RunQuiet<T>(Func<T> work, CancellationToken ct = default)
    {
        // What waits for the result goes on elsewhere (the pool), not on the quiet thread that made it: those run
        // only the heavy pieces.
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task.Factory.StartNew(() =>
        {
            if (ct.IsCancellationRequested)
            {
                done.TrySetCanceled(ct);
                return;
            }
            try
            {
                done.TrySetResult(work());
            }
            catch (OperationCanceledException e)
            {
                done.TrySetCanceled(e.CancellationToken);
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Quiet);
        return done.Task;
    }

    /// <inheritdoc cref="RunQuiet{T}(Func{T}, CancellationToken)"/>
    public static Task RunQuiet(Action work, CancellationToken ct = default) => RunQuiet(() =>
    {
        work();
        return true;
    }, ct);

    /// <summary>
    /// A fixed set of threads below the normal priority. A Parallel loop started on one of them runs on them too
    /// (it takes the scheduler of where it is called), sharing them with the other pieces in turns.
    /// </summary>
    private sealed class QuietScheduler(int threads) : TaskScheduler
    {
        private readonly BlockingCollection<Task> _tasks = [];
        private readonly object _startLock = new();
        private volatile bool _started;
        [ThreadStatic] private static bool _quietThread;

        public override int MaximumConcurrencyLevel => threads;

        protected override void QueueTask(Task task)
        {
            _tasks.Add(task);
            if (_started) return;
            lock (_startLock)
            {
                if (_started) return;
                _started = true;
                for (var i = 0; i < threads; i++)
                {
                    var thread = new Thread(Work) { IsBackground = true, Name = "MomentFinder background work " + (i + 1) };
                    // The window, the video and whatever else the user does get the processor first.
                    try { thread.Priority = ThreadPriority.BelowNormal; } catch (PlatformNotSupportedException) { }
                    thread.Start();
                }
            }
        }

        private void Work()
        {
            _quietThread = true;
            // Linux does nothing with a thread's priority; it has niceness instead, which a thread may raise for
            // itself (and the threads it starts take it over). On macOS this call would be for the whole program.
            if (OperatingSystem.IsLinux())
            {
                try { setpriority(0, 0, 19); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
            }
            foreach (var task in _tasks.GetConsumingEnumerable()) TryExecuteTask(task);
        }

        // Only on a quiet thread: a loop started there works along, one started elsewhere waits for the quiet threads.
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => _quietThread && TryExecuteTask(task);

        protected override IEnumerable<Task> GetScheduledTasks() => _tasks.ToArray();

        [System.Runtime.InteropServices.DllImport("libc")]
        private static extern int setpriority(int which, int who, int priority);
    }
}
