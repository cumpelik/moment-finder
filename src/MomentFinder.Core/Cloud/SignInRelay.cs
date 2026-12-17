using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web;

namespace MomentFinder.Cloud;

/// <summary>
/// Where the browser lands after the OneDrive or Google sign-in. rclone waits for it on 127.0.0.1 and ends as soon as
/// it has the code, before its page has reached the browser; the browser tries again and shows "localhost refused to
/// connect", while the sign-in went through. The browser tries localhost on ::1 first, so this waits there: it hands
/// the code on to rclone and answers the browser itself, with a page that says it is done, as long as the tab asks.
/// </summary>
public sealed class SignInRelay : IDisposable
{
    private readonly TcpListener _listener;
    private readonly int _port;
    private readonly string _provider;
    private readonly CancellationTokenSource _stop = new();
    private int _handedOn;

    private SignInRelay(TcpListener listener, int port, string provider)
    {
        _listener = listener;
        _port = port;
        _provider = provider;
    }

    /// <summary>Waits on ::1 at rclone's port; null where that cannot be (no IPv6): the browser then reaches rclone itself.</summary>
    public static SignInRelay? Start(int port, string provider, IPAddress? at = null)
    {
        try
        {
            var listener = new TcpListener(at ?? IPAddress.IPv6Loopback, port);
            listener.Start();
            var relay = new SignInRelay(listener, port, provider);
            _ = relay.ServeAsync();
            return relay;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>A while after the sign-in: a tab may still ask again, and gets the page then.</summary>
    public void StopLater(TimeSpan after) => _stop.CancelAfter(after);

    public void Dispose() => _stop.Cancel();

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = AnswerAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
        finally
        {
            _listener.Stop();
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var target = await ReadTargetAsync(stream, timeout.Token);
            if (target == null) return;
            var query = HttpUtility.ParseQueryString(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "");
            string status, body;
            if (!target.StartsWith("/?", StringComparison.Ordinal) && target != "/")
                (status, body) = ("404 Not Found", "");
            else if (query["error"] is { } error)
            {
                await HandOnAsync(target, timeout.Token);
                (status, body) = ("200 OK", Page($"The sign-in to {_provider} did not go through",
                    $"{query["error_description"] ?? error}. Go back to MomentFinder and try again."));
            }
            else
            {
                if (query["code"] != null) await HandOnAsync(target, timeout.Token);
                (status, body) = ("200 OK", Page($"Signed in to {_provider}", "MomentFinder goes on by itself. You can close this tab."));
            }
            var bytes = Encoding.UTF8.GetBytes(body);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, timeout.Token);
            await stream.WriteAsync(bytes, timeout.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
        {
            // The tab went away.
        }
    }

    /// <summary>The path and query of the request ("/?code=..."), or null when it is not a GET.</summary>
    private static async Task<string?> ReadTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var head = new StringBuilder();
        var buffer = new byte[4096];
        while (!head.ToString().Contains("\r\n\r\n") && head.Length < 65536)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            head.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
        var parts = head.ToString().Split("\r\n")[0].Split(' ');
        return parts.Length >= 2 && parts[0] == "GET" ? parts[1] : null;
    }

    /// <summary>The code (or the refusal) to rclone, once: a tab asking again must not send it twice.</summary>
    private async Task HandOnAsync(string target, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _handedOn, 1) == 1) return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var answer = await http.GetAsync($"http://127.0.0.1:{_port}{target}", ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // rclone ends as soon as it has the code, and does not always finish its answer: it has the code all the same.
        }
    }

    private static string Page(string title, string text) =>
        $"""
         <!doctype html><html><head><meta charset="utf-8"><title>MomentFinder</title></head>
         <body style="font-family:system-ui,sans-serif;max-width:520px;margin:80px auto;padding:0 16px;color:#222">
         <h2>{WebUtility.HtmlEncode(title)}</h2><p>{WebUtility.HtmlEncode(text)}</p></body></html>
         """;
}
