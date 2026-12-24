using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MomentFinder.Cloud;

public sealed record RemoteFile(string Path, long Size, DateTimeOffset ModTime);

public sealed class RcloneException(string message) : Exception(message);

/// <summary>
/// rclone (MIT) does the cloud work: S3 and compatible storage, OneDrive, Google Drive and many more, and
/// the client-side encryption (its "crypt" remote: file contents and names encrypted before upload, the
/// provider sees only noise). Encrypted data can be read back with plain rclone and the password, even
/// without MomentFinder. Our remotes live in a private rclone.conf in the library folder.
/// </summary>
public sealed partial class Rclone
{
    private readonly string _configPath;
    private static readonly Lazy<string?> Exe = new(Locate);

    public Rclone(string configPath) => _configPath = configPath;

    public static bool IsAvailable => Exe.Value != null;

    /// <summary>What it says when the storage could not be reached at all: no internet, or the computer had only just woken up.</summary>
    public const string UnreachableText = "The storage could not be reached: no internet connection, or the computer had only just woken up. "
        + "That is all right: it is tried again by itself, and nothing is lost.";

    private static readonly string[] NetworkParts =
    [
        "no such host", "dial tcp", "read tcp", "write tcp", "send request failed", "connection refused", "connection reset",
        "connection attempt failed", "wsarecv", "wsasend", "i/o timeout", "network is unreachable", "TLS handshake timeout",
    ];

    /// <summary>The error says the storage was not reached (the network), not that the storage said no.</summary>
    public static bool Unreachable(string error) => NetworkParts.Any(part => error.Contains(part, StringComparison.OrdinalIgnoreCase));

    private static string? Locate()
    {
        var exe = OperatingSystem.IsWindows() ? "rclone.exe" : "rclone";
        var dirs = new List<string?>
        {
            Environment.GetEnvironmentVariable("MOMENTFINDER_RCLONE"),
            Path.Combine(AppContext.BaseDirectory, "tools"),
            AppContext.BaseDirectory,
        };
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        if (OperatingSystem.IsMacOS()) dirs.AddRange(["/opt/homebrew/bin", "/usr/local/bin"]);
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var path = Path.Combine(dir, exe);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public async Task<string> RunAsync(IEnumerable<string> args, CancellationToken ct, Action<string>? onStderrLine = null)
    {
        var stderr = new StringBuilder();
        var (exit, output) = await ExecAsync(args, ct, line =>
        {
            stderr.AppendLine(line);
            onStderrLine?.Invoke(line);
        });
        if (exit != 0)
        {
            var message = stderr.ToString().Split('\n').LastOrDefault(l => l.Contains("ERROR") || l.Contains("Failed"))?.Trim()
                          ?? stderr.ToString().Trim();
            throw new RcloneException(string.IsNullOrEmpty(message) ? $"rclone failed ({exit})" : message);
        }
        return output;
    }

    /// <summary>Runs rclone to its end and gives its exit code and output; what it writes to stderr goes to the caller line by line.</summary>
    private async Task<(int Exit, string Output)> ExecAsync(IEnumerable<string> args, CancellationToken ct, Action<string> onStderrLine)
    {
        if (Exe.Value is not { } exe) throw new RcloneException("rclone is not installed");
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(_configPath);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new RcloneException("Cannot start rclone");
        // A copy left running after the application was ended (from the debugger, or killed) went on copying the
        // same files beside the next one.
        ChildProcesses.EndWithThisOne(p);
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = Task.Run(async () =>
        {
            while (await p.StandardError.ReadLineAsync(ct) is { } line) onStderrLine(line);
        }, ct);
        try
        {
            await p.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }
        await errTask;
        return (p.ExitCode, await stdout);
    }

    private static Version? _version;

    /// <summary>The version of the rclone in use (the installer brings its own; on Linux it may be the system's, years older).</summary>
    public async Task<Version> VersionAsync(CancellationToken ct)
    {
        if (_version != null) return _version;
        var m = VersionNumber().Match(await RunAsync(["version"], ct));
        return _version = m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : new Version(0, 0);
    }

    [GeneratedRegex(@"rclone v(\d+)\.(\d+)")]
    private static partial Regex VersionNumber();

    /// <summary>
    /// Starts rclone and leaves it running (a server): the caller ends it. What it writes is read and dropped, so
    /// it never waits for somebody to read it. It does not outlive this process, also when this one is ended the
    /// hard way: on Windows the system sees to it (ChildProcesses), elsewhere a shell beside it watches this process.
    /// </summary>
    public Process Start(IEnumerable<string> args)
    {
        if (Exe.Value is not { } exe) throw new RcloneException("rclone is not installed");
        var watched = !OperatingSystem.IsWindows() && File.Exists("/bin/sh");
        var psi = new ProcessStartInfo(watched ? "/bin/sh" : exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (watched)
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"\"$@\" & c=$!; trap 'kill $c 2>/dev/null' TERM INT; " +
                                 $"while kill -0 {Environment.ProcessId} 2>/dev/null && kill -0 $c 2>/dev/null; do sleep 1; done; kill $c 2>/dev/null");
            psi.ArgumentList.Add("sh");
            psi.ArgumentList.Add(exe);
        }
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(_configPath);
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi) ?? throw new RcloneException("Cannot start rclone");
        ChildProcesses.EndWithThisOne(p);
        p.StandardInput.Close();
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    /// <summary>Creates or replaces a remote; secret values are passed as given and obscured by rclone.</summary>
    public Task CreateRemoteAsync(string name, string type, IReadOnlyDictionary<string, string> parameters, CancellationToken ct)
    {
        var args = new List<string> { "config", "create", name, type };
        foreach (var (k, v) in parameters)
        {
            args.Add(k);
            args.Add(v);
        }
        args.Add("--obscure");
        args.Add("--non-interactive");
        return RunAsync(args, ct);
    }

    public Task DeleteRemoteAsync(string name, CancellationToken ct) => RunAsync(["config", "delete", name], ct);

    /// <summary>Every remote of the config with its settings as stored (passwords stay obscured).</summary>
    public async Task<Dictionary<string, Dictionary<string, string>>> DumpAsync(CancellationToken ct)
    {
        if (!File.Exists(_configPath)) return [];
        using var doc = JsonDocument.Parse(await RunAsync(["config", "dump"], ct));
        var remotes = new Dictionary<string, Dictionary<string, string>>();
        foreach (var remote in doc.RootElement.EnumerateObject())
            remotes[remote.Name] = remote.Value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString());
        return remotes;
    }

    /// <summary>A config file with these remotes, as DumpAsync gave them.</summary>
    public static void WriteConfig(string path, IReadOnlyDictionary<string, Dictionary<string, string>> remotes)
    {
        var text = new StringBuilder();
        foreach (var (name, settings) in remotes)
        {
            text.Append('[').Append(name).Append("]\n");
            foreach (var (key, value) in settings) text.Append(key).Append(" = ").Append(value.ReplaceLineEndings(" ")).Append('\n');
            text.Append('\n');
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.ToString());
    }

    /// <summary>
    /// The times of a listing are the files' own (what the file had on the disk it came from) unless told otherwise.
    /// An S3 storage keeps that beside the file and answers it with a request for every single file: a folder of
    /// 20 000 photos takes ten minutes to list. With the times of when the file came to the storage (uploadTimes)
    /// the same listing takes two seconds: for everything that only needs the names and sizes.
    /// </summary>
    private static string[] ListArgs(bool uploadTimes, params string[] rest) =>
        uploadTimes ? ["lsjson", "-R", "--files-only", "--no-mimetype", "--use-server-modtime", .. rest] : ["lsjson", "-R", "--files-only", "--no-mimetype", .. rest];

    /// <summary>Files down to a depth (1 = directly in the folder); an empty list when the folder is not there.</summary>
    public async Task<List<RemoteFile>> ListAsync(string remotePath, int depth, CancellationToken ct, bool uploadTimes = false)
    {
        try
        {
            return Parse(await RunAsync(ListArgs(uploadTimes, "--max-depth", depth.ToString(CultureInfo.InvariantCulture), remotePath), ct));
        }
        catch (RcloneException e) when (e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
    }

    /// <summary>What is right in a folder: its folders and its files.</summary>
    public sealed record Entry(string Name, bool IsFolder, long Size, DateTimeOffset ModTime);

    public async Task<List<Entry>> EntriesAsync(string remotePath, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await RunAsync(["lsjson", "--no-mimetype", "--max-depth", "1", remotePath], ct));
        return doc.RootElement.EnumerateArray().Select(e => new Entry(e.GetProperty("Name").GetString()!, e.GetProperty("IsDir").GetBoolean(),
            Math.Max(0, e.GetProperty("Size").GetInt64()),
            DateTimeOffset.TryParse(e.GetProperty("ModTime").GetString(), CultureInfo.InvariantCulture, out var time) ? time : default)).ToList();
    }

    public async Task<List<string>> DirsAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await RunAsync(["lsjson", "--dirs-only", "--max-depth", "1", remotePath], ct));
            return doc.RootElement.EnumerateArray().Select(e => e.GetProperty("Path").GetString()!).ToList();
        }
        catch (RcloneException e) when (e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
    }

    /// <summary>
    /// The browser sign-in of OneDrive or Google Drive: rclone waits for the login and prints the token. With a client
    /// id the sign-in is for that application, not rclone's own. The browser always asks which account: signed in
    /// already, it would take that one without a word (a OneDrive was connected to the wrong Microsoft account so).
    /// </summary>
    public async Task<string> AuthorizeAsync(string backend, CancellationToken ct, string? clientId = null)
    {
        List<string> args = ["authorize", backend, "--auth-no-open-browser"];
        // A public application has no secret: an empty one makes rclone send none.
        if (clientId != null) args.InsertRange(2, [clientId, ""]);
        Task? opened = null;
        SignInRelay? relay = null;
        var provider = backend == "onedrive" ? "OneDrive" : backend == "drive" ? "Google Drive" : backend;
        string output;
        try
        {
            output = await RunAsync(args, ct, line =>
            {
                if (opened != null || LocalSignIn().Match(line) is not { Success: true } m) return;
                relay = SignInRelay.Start(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), provider);
                opened = OpenSignInAsync(m.Value, ct);
            });
            if (opened != null) await opened;
        }
        finally
        {
            relay?.StopLater(TimeSpan.FromMinutes(2));
        }
        var token = TokenBlock().Match(output);
        if (!token.Success) throw new RcloneException("The sign-in did not return a token");
        return token.Groups[1].Value.Trim();
    }

    /// <summary>rclone's page sends the browser on to the provider: that address, with the account choice, goes to the browser.</summary>
    private static async Task OpenSignInAsync(string local, CancellationToken ct)
    {
        var url = local;
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
            using var answer = await http.GetAsync(local, ct);
            if (answer.Headers.Location is { IsAbsoluteUri: true } provider) url = WithAccountChoice(provider.AbsoluteUri);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // rclone's own page then: it signs in all the same.
        }
        OpenBrowser(url);
    }

    /// <summary>The provider's sign-in address asking which account (prompt=select_account, beside any prompt there).</summary>
    public static string WithAccountChoice(string url)
    {
        var m = PromptParameter().Match(url);
        if (!m.Success) return url + (url.Contains('?') ? "&" : "?") + "prompt=select_account";
        var value = Uri.UnescapeDataString(m.Groups[2].Value.Replace('+', ' '));
        if (value.Split(' ').Contains("select_account")) return url;
        return url[..m.Groups[2].Index] + Uri.EscapeDataString(value + " select_account") + url[(m.Groups[2].Index + m.Groups[2].Length)..];
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            using var _ = OperatingSystem.IsWindows()
                ? Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })
                : Process.Start(OperatingSystem.IsMacOS() ? "open" : "xdg-open", [url]);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No browser to open: the sign-in waits until it is stopped.
        }
    }

    [GeneratedRegex(@"http://127\.0\.0\.1:(\d+)/auth\?state=[^\s""]+")]
    private static partial Regex LocalSignIn();

    [GeneratedRegex(@"([?&]prompt=)([^&]*)")]
    private static partial Regex PromptParameter();

    [GeneratedRegex(@"--->\s*(\{.*?\})\s*<---", RegexOptions.Singleline)]
    private static partial Regex TokenBlock();

    /// <summary>Checks that the remote answers (and the bucket or folder exists or can be made).</summary>
    public async Task TestAsync(string remotePath, CancellationToken ct)
    {
        await RunAsync(["mkdir", remotePath], ct);
        await RunAsync(["lsjson", "--max-depth", "1", remotePath], ct);
    }

    /// <summary>All the files of a folder, its folders inside too.</summary>
    public async Task<List<RemoteFile>> ListAsync(string remotePath, CancellationToken ct, bool uploadTimes = false)
    {
        return Parse(await RunAsync(ListArgs(uploadTimes, remotePath), ct));
    }

    private static List<RemoteFile> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var files = new List<RemoteFile>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            files.Add(new RemoteFile(
                e.GetProperty("Path").GetString()!,
                e.GetProperty("Size").GetInt64(),
                DateTimeOffset.Parse(e.GetProperty("ModTime").GetString()!, CultureInfo.InvariantCulture)));
        }
        return files;
    }

    public Task DownloadAsync(string remoteFile, string localPath, CancellationToken ct) => DownloadAsync(remoteFile, localPath, null, ct);

    /// <summary>
    /// One file; with progress, from rclone's statistics (a large file says how far it is). Streams above one fetch
    /// parts of the file at once: one connection to IDrive e2 gives 5-11 MB/s and sometimes stalls for seconds
    /// (13 MB in 0.7-4.5 s), eight give 13 MB in 0.7-1.4 s. The parts are small (rclone 1.64 and newer): with its own
    /// 64 MB parts a video of 132 MB had only two of them, so two streams ran whatever was asked (4 MB/s on a line of
    /// 30); 24 streams of 4 MB parts took 20 MB/s (133 MB in 6-7 s instead of 30-36, 790 MB in 36 s instead of 64).
    /// </summary>
    public async Task DownloadAsync(string remoteFile, string localPath, IProgress<CopyProgress>? progress, CancellationToken ct,
        int streams = 1)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        var tmp = localPath + ".part";
        List<string> args = ["copyto", remoteFile, tmp];
        if (streams > 1)
        {
            args.AddRange(["--multi-thread-cutoff", "1M", "--multi-thread-streams", streams.ToString(CultureInfo.InvariantCulture)]);
            try
            {
                if (await VersionAsync(ct) >= new Version(1, 64)) args.AddRange(["--multi-thread-chunk-size", "4M"]);
            }
            catch (RcloneException)
            {
                // Unknown version: the flags every version knows.
            }
        }
        if (progress == null) await RunAsync(args, ct);
        else
            await RunAsync([.. args, "--stats", "1s", "--stats-one-line", "--stats-log-level", "NOTICE"], ct, line =>
            {
                if (ParseStats(line) is { } p) progress.Report(p);
            });
        File.Move(tmp, localPath, true);
    }

    public Task UploadAsync(string localFile, string remoteFile, CancellationToken ct) =>
        RunAsync(["copyto", localFile, remoteFile], ct);

    /// <summary>A small text file of the cloud; null when it is not there.</summary>
    public async Task<string?> ReadTextAsync(string remoteFile, CancellationToken ct)
    {
        try
        {
            var text = await RunAsync(["cat", remoteFile], ct);
            return text.Length == 0 ? null : text;
        }
        catch (RcloneException e) when (e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                                         e.Message.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    /// <summary>Moves a file inside one cloud (the provider copies it there, nothing goes over this computer's line).</summary>
    public Task MoveFileAsync(string from, string to, CancellationToken ct) => RunAsync(["moveto", from, to], ct);

    /// <summary>
    /// Copies only these files (paths relative to both folders) from one folder to the other. Many small files
    /// (thumbnails) go faster over more connections at once: 500 of them from IDrive e2 in 8 s over 4, in 3 s over 16.
    /// </summary>
    public async Task CopyFilesAsync(string from, string to, IReadOnlyCollection<string> files, IProgress<CopyProgress>? progress, CancellationToken ct,
        int transfers = 4)
    {
        if (files.Count == 0) return;
        var list = await WriteListAsync(files, ct);
        try
        {
            // The later number is the one that counts.
            await CopyAsync(from, to, ["--files-from-raw", list, "--no-traverse", "--transfers", transfers.ToString(CultureInfo.InvariantCulture)], progress, ct);
        }
        finally
        {
            File.Delete(list);
        }
    }

    /// <summary>
    /// What became of the files of a batch. Done: said so by rclone. Failed: each with rclone's reason. Error: the
    /// run as a whole did not end well (the storage did not answer, the key was refused): of the files in neither
    /// list nothing is known then; without it they are where they should be (copied now, or there already).
    /// </summary>
    public sealed record BatchResult(HashSet<string> Done, Dictionary<string, string> Failed, string? Error);

    /// <summary>How far a batch is, from rclone's statistics.</summary>
    public sealed record BatchStats(long Bytes, long TotalBytes, double Speed, int Files);

    /// <summary>
    /// Copies, moves or deletes these files (paths relative to the folders; "delete" has no target) in one run of
    /// rclone, several at once over connections it keeps open, and says what became of each of them. A file that
    /// fails does not stop the others.
    /// </summary>
    public async Task<BatchResult> BatchAsync(string verb, string from, string? to, IReadOnlyCollection<string> files,
        Action<string>? onDone, Action<BatchStats>? onStats, CancellationToken ct, IEnumerable<string>? extraArgs = null)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (files.Count == 0) return new BatchResult(done, failed, null);
        var list = await WriteListAsync(files, ct);
        string? last = null;
        try
        {
            var args = new List<string> { verb, from };
            if (to != null) args.Add(to);
            args.AddRange(["--files-from-raw", list, "--use-json-log", "--log-level", "INFO", "--stats", "1s", "--stats-log-level", "NOTICE",
                "--transfers", "8", "--checkers", "16"]);
            if (verb != "delete") args.Add("--no-traverse");
            // The later number is the one that counts.
            if (extraArgs != null) args.AddRange(extraArgs);
            var (exit, _) = await ExecAsync(args, ct, line =>
            {
                if (line.Length == 0 || line[0] != '{') return;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var level = root.TryGetProperty("level", out var l) ? l.GetString() : null;
                    var message = root.TryGetProperty("msg", out var m) ? m.GetString() ?? "" : "";
                    if (root.TryGetProperty("stats", out var stats) && stats.ValueKind == JsonValueKind.Object)
                    {
                        onStats?.Invoke(new BatchStats(Number(stats, "bytes"), Number(stats, "totalBytes"),
                            stats.TryGetProperty("speed", out var speed) && speed.ValueKind == JsonValueKind.Number ? speed.GetDouble() : 0,
                            (int)Number(stats, "transfers")));
                        return;
                    }
                    // A file's own line names it; the folders rclone works in are named too (their type says so).
                    var file = root.TryGetProperty("object", out var o) && o.ValueKind == JsonValueKind.String &&
                               (!root.TryGetProperty("objectType", out var type) || type.GetString() is not { } t || !t.EndsWith(".Fs", StringComparison.Ordinal))
                        ? o.GetString() : null;
                    if (level == "error")
                    {
                        if (file != null) lock (failed) failed[file] = message;
                        else if (!message.StartsWith("Attempt ", StringComparison.Ordinal)) last = message;
                    }
                    else if (file != null && (message.StartsWith("Copied", StringComparison.Ordinal) || message.StartsWith("Moved", StringComparison.Ordinal) ||
                                              message.StartsWith("Renamed", StringComparison.Ordinal) || message.StartsWith("Deleted", StringComparison.Ordinal)))
                    {
                        bool isNew;
                        lock (failed) isNew = done.Add(file);
                        if (isNew) onDone?.Invoke(file);
                    }
                }
                catch (JsonException)
                {
                    // Not a line of the log.
                }
            });
            // A file that failed at first and went at rclone's next try is done.
            foreach (var f in failed.Keys.Where(done.Contains).ToList())
                if (exit == 0) failed.Remove(f);
                else done.Remove(f);
            return new BatchResult(done, failed, exit == 0 || failed.Count > 0 && last == null ? null : last ?? $"rclone failed ({exit})");
        }
        finally
        {
            File.Delete(list);
        }

        static long Number(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }

    /// <summary>Deletes a folder with everything in it; nothing to do when it is not there.</summary>
    public async Task PurgeAsync(string remotePath, CancellationToken ct)
    {
        try
        {
            await RunAsync(["purge", remotePath], ct);
        }
        catch (RcloneException e) when (e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>Deletes these files (paths relative to the folder), then the folders left empty.</summary>
    public async Task DeleteFilesAsync(string folder, IReadOnlyCollection<string> files, CancellationToken ct)
    {
        if (files.Count == 0) return;
        var list = await WriteListAsync(files, ct);
        try
        {
            await RunAsync(["delete", folder, "--files-from-raw", list], ct);
            await RunAsync(["rmdirs", folder, "--leave-root"], ct);
        }
        finally
        {
            File.Delete(list);
        }
    }

    private static async Task<string> WriteListAsync(IEnumerable<string> files, CancellationToken ct)
    {
        var list = Path.Combine(Path.GetTempPath(), "momentfinder-files-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllLinesAsync(list, files, new UTF8Encoding(false), ct);
        return list;
    }

    public sealed record CopyProgress(long Bytes, long TotalBytes, int Percent, string Text);

    /// <summary>
    /// Copies a folder (new and changed files only; nothing is ever deleted at the target, so a file deleted
    /// by mistake locally stays in the backup). Progress comes from rclone's one-line statistics.
    /// </summary>
    public Task CopyAsync(string from, string to, IEnumerable<string> extraArgs, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        var args = new List<string> { "copy", from, to, "--stats", "1s", "--stats-one-line", "--stats-log-level", "NOTICE", "--transfers", "4" };
        args.AddRange(extraArgs);
        return RunAsync(args, ct, line =>
        {
            if (progress == null) return;
            if (ParseStats(line) is { } p) progress.Report(p);
        });
    }

    // "2026/11/21 10:00:49 NOTICE: 341.238 MiB / 1.367 GiB, 24%, 13.688 MiB/s, ETA 1m17s (xfr#0/11)"
    [GeneratedRegex(@"([\d.]+\s*\w*B)\s*/\s*([\d.]+\s*\w*B),\s*(\d+)%(?:,\s*([\d.]+\s*\w*B)/s)?(?:,\s*ETA\s*(\S+))?(?:\s*\(xfr#(\d+)/(\d+)\))?")]
    private static partial Regex StatsLine();

    /// <summary>rclone's statistics in words: "341 MB of 1.4 GB, 13.7 MB/s, 1 min 17 s left, 0 of 11 files done".</summary>
    internal static CopyProgress? ParseStats(string line)
    {
        var m = StatsLine().Match(line);
        if (!m.Success) return null;
        var done = ParseSize(m.Groups[1].Value);
        var total = ParseSize(m.Groups[2].Value);
        var parts = new List<string> { $"{Size(done)} of {Size(total)}" };
        if (m.Groups[4].Success && ParseSize(m.Groups[4].Value) is > 0 and var speed) parts.Add($"{Size(speed)}/s");
        if (m.Groups[5].Success && Left(m.Groups[5].Value) is { } left) parts.Add(left);
        if (m.Groups[6].Success) parts.Add($"{m.Groups[6].Value} of {m.Groups[7].Value} files done");
        return new CopyProgress(done, total, int.TryParse(m.Groups[3].Value, out var pct) ? pct : 0, string.Join(", ", parts));
    }

    /// <summary>A size in words: "1.4 GB", "341 MB", "12 KB".</summary>
    public static string SizeText(long bytes) => Size(bytes);

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes >> 20).ToString("N0", CultureInfo.InvariantCulture) + " MB",
        0 => "0 KB",
        _ => Math.Max(1, bytes >> 10).ToString("N0", CultureInfo.InvariantCulture) + " KB",
    };

    /// <summary>"1h2m17s" as "1 h 2 min left"; nothing while rclone does not know yet ("-").</summary>
    private static string? Left(string eta)
    {
        var m = Regex.Match(eta, @"^(?:(\d+)d)?(?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?$");
        if (!m.Success || eta.Length == 0) return null;
        int Part(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
        var (d, h, min, sec) = (Part(1), Part(2), Part(3), Part(4));
        return d > 0 ? $"{d} d {h} h left" : h > 0 ? $"{h} h {min} min left" : min > 0 ? $"{min} min {sec} s left" : $"{sec} s left";
    }

    internal static long ParseSize(string s)
    {
        var m = Regex.Match(s.Trim(), @"^([\d.]+)\s*(\w*)B$");
        if (!m.Success) return 0;
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var unit = m.Groups[2].Value.TrimEnd('i').ToUpperInvariant();
        var power = unit switch { "K" => 1, "M" => 2, "G" => 3, "T" => 4, _ => 0 };
        return (long)(n * Math.Pow(1024, power));
    }
}
