using System.Diagnostics;
using Avalonia.Threading;

namespace MomentFinder.App.Services;

/// <summary>
/// Notes every time the window did not answer for a while (a click would have waited that long), with what the
/// program was doing: the file stalls.log in the data folder. "It sometimes gets stuck" says nothing about why;
/// a line per stall, with the background step of that moment, does.
/// A thread of its own asks the window's thread a few times a second (at the priority of a click) and measures how
/// long the answer takes.
/// </summary>
public sealed class StallLog
{
    private static readonly TimeSpan Noted = TimeSpan.FromMilliseconds(300);
    private const long MaxBytes = 512 * 1024;

    private readonly string _file;
    private readonly Func<string> _doing;
    private long _answered;

    private StallLog(string file, Func<string> doing)
    {
        _file = file;
        _doing = doing;
    }

    /// <param name="doing">What the background work does now, in a few words; asked from the watching thread.</param>
    public static void Start(string dataDir, Func<string> doing)
    {
        var log = new StallLog(Path.Combine(dataDir, "stalls.log"), doing);
        // Above the normal priority: it has to get its turn exactly when the computer is busy.
        new Thread(log.Watch) { IsBackground = true, Name = "MomentFinder stall watch", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private void Watch()
    {
        // The start (windows being made, the library opened) is not what this is about.
        Thread.Sleep(TimeSpan.FromSeconds(15));
        using var process = Process.GetCurrentProcess();
        for (long ask = 1; ; ask++)
        {
            var asked = Stopwatch.GetTimestamp();
            var n = ask;
            Dispatcher.UIThread.Post(() => Volatile.Write(ref _answered, n), DispatcherPriority.Input);
            string? then = null;
            var cpu = TimeSpan.Zero;
            var collections = 0;
            while (Volatile.Read(ref _answered) != ask)
            {
                Thread.Sleep(25);
                if (then != null || Stopwatch.GetElapsedTime(asked) < Noted) continue;
                // What was going on while it stood still, taken while it still does.
                then = Doing();
                process.Refresh();
                cpu = process.TotalProcessorTime;
                collections = GC.CollectionCount(2);
            }
            var took = Stopwatch.GetElapsedTime(asked);
            // Hours: the computer slept.
            if (then != null && took < TimeSpan.FromMinutes(5))
            {
                process.Refresh();
                // The processor the whole program used from the moment the stall was noticed to its end, in cores.
                var measured = took - Noted;
                var cores = measured > TimeSpan.FromMilliseconds(50) ? (process.TotalProcessorTime - cpu) / measured : double.NaN;
                var line = FormattableString.Invariant(
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  the window stood still {took.TotalSeconds:0.0} s  |  {then}  |  pool: {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} waiting");
                if (!double.IsNaN(cores)) line += FormattableString.Invariant($"  |  the program used {cores:0.0} of {Environment.ProcessorCount} cores");
                if (GC.CollectionCount(2) > collections) line += "  |  a full memory cleanup ran";
                Write(line);
            }
            Thread.Sleep(100);
        }
    }

    private string Doing()
    {
        try
        {
            return _doing();
        }
        catch (Exception)
        {
            return "";
        }
    }

    private void Write(string line)
    {
        try
        {
            // Kept small: the older half goes when it grows.
            if (File.Exists(_file) && new FileInfo(_file).Length > MaxBytes)
            {
                var lines = File.ReadAllLines(_file);
                File.WriteAllLines(_file, lines[(lines.Length / 2)..]);
            }
            File.AppendAllText(_file, line + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth more than that.
        }
    }
}
