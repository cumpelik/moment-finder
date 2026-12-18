using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MomentFinder.Memories;

namespace MomentFinder.App.ViewModels;

/// <summary>One movie asked for, as its card shows it: how far it is, where it is, or why it could not be made.</summary>
public sealed partial class MovieRow(long id) : ObservableObject
{
    public long Id { get; } = id;
    public string OutFile { get; set; } = "";
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private bool _progressKnown;
    [ObservableProperty] private bool _open;
    [ObservableProperty] private bool _running;
    [ObservableProperty] private bool _done;
    /// <summary>It could not be made, or shots were left out: shown in orange.</summary>
    [ObservableProperty] private bool _attention;
    [ObservableProperty] private bool _canRetry;
}

/// <summary>
/// The movies being made and made (Make a video on the page Memories): their cards on that page, and the one line
/// of it What is going on shows.
/// </summary>
public sealed partial class MovieJobsViewModel : ObservableObject
{
    private readonly MovieJobs _jobs;
    private int _reading;
    private bool _again;

    public ObservableCollection<MovieRow> Rows { get; } = [];
    [ObservableProperty] private bool _hasRows;
    /// <summary>One is being made right now.</summary>
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private bool _progressKnown;
    /// <summary>What is being made and how far, or what waits.</summary>
    [ObservableProperty] private string _statusText = "";
    /// <summary>How many wait or are being made.</summary>
    [ObservableProperty] private int _openCount;
    [ObservableProperty] private bool _attention;
    [ObservableProperty] private string _attentionText = "";

    /// <summary>The view opens the file (false: shows it in its folder).</summary>
    public event Action<string, bool>? OpenRequested;

    public MovieJobsViewModel(MovieJobs jobs)
    {
        _jobs = jobs;
        jobs.Changed += () => Dispatcher.UIThread.Post(Reload);
        Reload();
    }

    /// <summary>The list as the library has it now, read off the window's thread; a change meanwhile reads once more.</summary>
    private void Reload()
    {
        if (Interlocked.Exchange(ref _reading, 1) == 1)
        {
            _again = true;
            return;
        }
        _ = Task.Run(() =>
        {
            List<MovieJob>? jobs = null;
            try
            {
                jobs = _jobs.List();
            }
            catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                // The library is busy: the next change shows it.
            }
            Dispatcher.UIThread.Post(() =>
            {
                Interlocked.Exchange(ref _reading, 0);
                if (jobs != null) Show(jobs);
                if (_again)
                {
                    _again = false;
                    Reload();
                }
            });
        });
    }

    private void Show(List<MovieJob> jobs)
    {
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (jobs.All(j => j.Id != Rows[i].Id)) Rows.RemoveAt(i);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var row = Rows.FirstOrDefault(r => r.Id == job.Id);
            if (row == null) Rows.Insert(Math.Min(i, Rows.Count), row = new MovieRow(job.Id));
            var name = Path.GetFileName(job.OutFile);
            row.OutFile = job.OutFile;
            row.Running = job.State == MovieStates.Running;
            row.Open = job.IsOpen;
            row.Done = job.State == MovieStates.Done;
            row.CanRetry = job.State is MovieStates.Failed or MovieStates.Stopped;
            row.Attention = job.State == MovieStates.Failed || row.Done && job.Message != null;
            row.ProgressKnown = row.Running && job.Total > 0;
            row.Percent = job.Total > 0 ? 100.0 * job.Done / job.Total : 0;
            row.Title = job.State switch
            {
                MovieStates.Running => $"Making the video {name}",
                MovieStates.Waiting => _jobs.Paused ? $"The video {name} waits: making videos is paused" : $"The video {name} waits for its turn",
                MovieStates.Done => $"The video {name} is ready",
                MovieStates.Failed => $"The video {name} could not be made",
                _ => $"The video {name} was stopped",
            };
            row.Detail = job.State switch
            {
                MovieStates.Running => job.Message ?? "Starting...",
                MovieStates.Done => job.Message is { } left ? $"{job.OutFile}\n{left}" : job.OutFile,
                MovieStates.Failed => job.Message ?? "",
                MovieStates.Stopped => "The shots made so far are kept: Try again goes on from there.",
                _ => "",
            };
        }
        HasRows = Rows.Count > 0;
        var running = Rows.FirstOrDefault(r => r.Running);
        Busy = running != null;
        Percent = running?.Percent ?? 0;
        ProgressKnown = running?.ProgressKnown ?? false;
        OpenCount = Rows.Count(r => r.Open);
        var waiting = OpenCount - (running != null ? 1 : 0);
        StatusText = running != null ? $"{running.Title}: {running.Detail}" + (waiting > 0 ? $" ({waiting} more waiting)" : "")
            : OpenCount > 0 ? $"{OpenCount} to make" : "";
        var failed = Rows.Where(r => r.CanRetry && r.Attention).ToList();
        Attention = failed.Count > 0;
        AttentionText = failed.Count > 0 ? $"{failed[0].Title}: {failed[0].Detail}" : "";
    }

    [RelayCommand]
    private void Stop(MovieRow row) => _jobs.Stop(row.Id);

    [RelayCommand]
    private void Retry(MovieRow row) => _jobs.Retry(row.Id);

    /// <summary>Off the list; the file of a finished one stays where it is.</summary>
    [RelayCommand]
    private void Remove(MovieRow row) => _jobs.Remove(row.Id);

    [RelayCommand]
    private void PlayFile(MovieRow row) => OpenRequested?.Invoke(row.OutFile, true);

    [RelayCommand]
    private void ShowInFolder(MovieRow row) => OpenRequested?.Invoke(row.OutFile, false);
}
