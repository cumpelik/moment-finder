using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MomentFinder.App.Services;
using MomentFinder.Buckets;
using MomentFinder.Cloud;
using MomentFinder.Library;

namespace MomentFinder.App.ViewModels;

/// <summary>
/// Download: copies of photos and videos saved to a folder of this computer, several at once in the background
/// (those in the cloud are downloaded first). The card above the photos says how far, and at the end where they are.
/// </summary>
public sealed partial class DownloadsViewModel : ObservableObject
{
    private sealed record Request(MediaItem Item, string Folder, string? File);

    /// <summary>One being saved now, and how far it is.</summary>
    private sealed class Running(Request request, int index, bool fromCloud)
    {
        public Request Request { get; } = request;
        public int Index { get; } = index;
        public bool FromCloud { get; } = fromCloud;
        public long Bytes { get; set; }
    }

    /// <summary>
    /// Several at once: each file from the cloud takes about a second before its bytes start to come, so photos one
    /// after another went at 4-5 MB/s, six at once at 15-19 MB/s on the same line (40 photos, 190 MB, in 10-13 s
    /// instead of 41-46). A big video fills the line by itself (it comes over many connections): two at most.
    /// </summary>
    private const int AtOnce = 6;
    private const int BigAtOnce = 2;
    private const long Big = 64L << 20;

    private readonly Queue<Request> _queue = new();
    private readonly List<Running> _running = [];
    private readonly SemaphoreSlim _big = new(BigAtOnce);
    private CancellationTokenSource? _stop;
    private int _total;
    private int _index;
    private int _ended;
    private long _bytesTotal;
    private long _bytesDone;
    private int _there;
    private readonly List<string> _saved = [];
    private readonly List<string> _failed = [];

    /// <summary>One is being saved now.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ButtonText))] private bool _busy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ButtonText))] private double _percent;
    [ObservableProperty] private string _statusText = "";
    /// <summary>The last ones are saved (or stopped): the card says where, until it is closed.</summary>
    [ObservableProperty] private bool _finished;
    [ObservableProperty] private string _finishedText = "";
    /// <summary>Some could not be saved: the card shows it in orange.</summary>
    [ObservableProperty] private bool _attention;

    /// <summary>The folder chosen last: the next Download starts there.</summary>
    public string? LastFolder { get; private set; }

    /// <summary>The player's button: what runs shows on it, also where the card above the photos is out of sight.</summary>
    public string ButtonText => Busy ? $"Downloading {Percent:0} %" : "Download";

    /// <summary>The view shows the file in its folder (or the folder itself).</summary>
    public event Action<string>? ShowRequested;

    /// <summary>Into the folder, each under its own name ("name (2)" when the name is taken).</summary>
    public void Add(IReadOnlyList<MediaItem> items, string folder)
    {
        LastFolder = folder;
        NewRound();
        foreach (var item in items) Enqueue(new Request(item, folder, null));
        Run();
    }

    /// <summary>One item as this file (the user chose its name; a file there is replaced).</summary>
    public void AddAs(MediaItem item, string file)
    {
        LastFolder = Path.GetDirectoryName(file);
        NewRound();
        Enqueue(new Request(item, LastFolder ?? "", file));
        Run();
    }

    /// <summary>
    /// A bucket copied out: each item as the file planned for it, in this order. Those there already from an earlier
    /// copy are only counted.
    /// </summary>
    public void AddPlanned(IReadOnlyList<ExportStep> steps)
    {
        if (steps.Count == 0) return;
        LastFolder = Path.GetDirectoryName(steps[0].Target);
        NewRound();
        foreach (var step in steps)
            if (step.There) _there++;
            else Enqueue(new Request(step.Item, Path.GetDirectoryName(step.Target) ?? "", step.Target));
        if (_queue.Count == 0 && !Busy)
        {
            FinishedText = Summary(false);
            Attention = false;
            Finished = true;
            return;
        }
        Run();
    }

    /// <summary>Nothing runs: what comes now starts a new count, and the last one's card goes.</summary>
    private void NewRound()
    {
        if (Busy) return;
        _total = _index = _ended = _there = 0;
        _bytesTotal = _bytesDone = 0;
        _saved.Clear();
        _failed.Clear();
        Finished = Attention = false;
    }

    private void Enqueue(Request request)
    {
        _queue.Enqueue(request);
        _total++;
        _bytesTotal += Math.Max(0, request.Item.Size);
    }

    private async void Run()
    {
        if (Busy) return;
        Busy = true;
        _stop = new CancellationTokenSource();
        var ct = _stop.Token;
        // The workers run on the window's thread between their awaits, so they share the counts without locks.
        // One added while the last worker was ending is taken by the next round.
        while (_queue.Count > 0 && !ct.IsCancellationRequested)
            await Task.WhenAll(Enumerable.Range(0, AtOnce).Select(_ => WorkAsync(ct)));
        var stopped = ct.IsCancellationRequested;
        _queue.Clear();
        _stop.Dispose();
        _stop = null;
        Busy = false;
        Percent = 0;
        StatusText = "";
        FinishedText = Summary(stopped);
        Attention = _failed.Count > 0;
        Finished = true;
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _queue.TryDequeue(out var r))
        {
            var name = r.Item.FileName;
            var size = Math.Max(0, r.Item.Size);
            var big = size >= Big;
            try
            {
                if (big) await _big.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            var running = new Running(r, ++_index, !MediaFiles.IsHere(r.Item));
            _running.Add(running);
            Show();
            // Made here, on the window's thread: the news of the download comes back to it.
            var progress = new Progress<Rclone.CopyProgress>(p =>
            {
                running.Bytes = p.Bytes;
                Show();
            });
            string? taken = null;
            try
            {
                Directory.CreateDirectory(r.Folder);
                var target = r.File ?? SaveCopy.FreeName(r.Folder, name);
                if (r.File == null)
                {
                    // Taken now, before it comes: another of the same name saved at the same time gets "(2)".
                    taken = target + ".part";
                    File.WriteAllBytes(taken, []);
                }
                await Task.Run(() => SaveCopy.SaveAsync(r.Item, target, progress, ct, waited: true), ct);
                taken = null;
                _saved.Add(target);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Stop: rclone ended by it says so in its own way, not only as a cancellation.
                return;
            }
            catch (Exception e)
            {
                // Whatever it was, it is said on the card and the next one goes on.
                _failed.Add($"{name}: {e.Message.Split('\n')[0].Trim()}");
            }
            finally
            {
                _running.Remove(running);
                if (big) _big.Release();
                // It did not come: the name is free again, and no empty file is left.
                if (taken != null)
                    try { File.Delete(taken); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            _bytesDone += size;
            _ended++;
            Show();
        }
    }

    private void Show()
    {
        if (_running.Count == 0) return;
        var moving = _running.Sum(r => Math.Min(r.Bytes, Math.Max(0, r.Request.Item.Size)));
        var done = Math.Min(_bytesDone + moving, _bytesTotal);
        Percent = _bytesTotal > 0 ? 100.0 * done / _bytesTotal : 100.0 * _ended / Math.Max(1, _total);
        if (_running is [var one])
        {
            var name = one.Request.Item.FileName;
            var text = one.FromCloud ? $"Downloading {name} from the cloud" : $"Copying {name}";
            var whole = Math.Max(0, one.Request.Item.Size);
            var size = one.Bytes <= 0 ? "" : whole > 0 ? $": {Rclone.SizeText(one.Bytes)} of {Rclone.SizeText(whole)}" : $": {Rclone.SizeText(one.Bytes)}";
            StatusText = text + size + (_total > 1 ? $" ({one.Index} of {_total})" : "");
        }
        else
        {
            var verb = _running.Any(r => r.FromCloud) ? "Downloading from the cloud" : "Copying";
            StatusText = $"{verb}, {_running.Count} at once: {Rclone.SizeText(done)} of {Rclone.SizeText(_bytesTotal)} " +
                         $"({_ended:N0} of {_total:N0} done)";
        }
    }

    private string Summary(bool stopped)
    {
        var folders = _saved.Select(Path.GetDirectoryName).Distinct().ToList();
        var where = folders is [{ } folder] ? $" to {folder}" : folders.Count == 0 && LastFolder != null ? $" to {LastFolder}" : "";
        var text = _total == 0 && _there > 0 ? $"All {Format.Count(_there, "file", "files")} were in {LastFolder} already, nothing to download."
            : _saved.Count == 0 ? (stopped ? "The download was stopped; nothing was saved." : "Nothing could be downloaded.")
            : _saved.Count == 1 && _total == 1 ? $"{Path.GetFileName(_saved[0])} is downloaded{where}."
            : _saved.Count == _total ? $"{Format.Count(_saved.Count, "file is", "files are")} downloaded{where}."
            : $"{_saved.Count:N0} of {_total:N0} files are downloaded{where}.";
        if (stopped && _saved.Count > 0) text = "Stopped. " + text;
        if (_there > 0 && _total > 0) text += $" {Format.Count(_there, "was", "were")} there already.";
        if (_failed.Count > 0)
            text += $" {Format.Count(_failed.Count, "file", "files")} could not be: " + string.Join("; ", _failed.Take(3)) +
                    (_failed.Count > 3 ? $" and {_failed.Count - 3:N0} more." : ".");
        return text;
    }

    /// <summary>The current one stops (its half is deleted) and those waiting are left; what is saved stays.</summary>
    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private void ShowInFolder()
    {
        if ((_saved.Count > 0 ? _saved[^1] : LastFolder) is { } where) ShowRequested?.Invoke(where);
    }

    [RelayCommand]
    private void Dismiss() => Finished = false;
}
