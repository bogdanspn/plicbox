using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Plicbox.Auth;

/// <summary>
/// The bits of HTTP a browser sign-in needs on the loopback port: reading where the browser came back to, and
/// answering it with a page. Only the request line is read; nothing else is served.
/// </summary>
internal static class Loopback
{
    /// <summary>The query of a request to <paramref name="path"/>, or null for any other path.</summary>
    public static Dictionary<string, string>? ParseQuery(string target, string path)
    {
        var q = target.IndexOf('?');
        if ((q < 0 ? target : target[..q]) != path) return null;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q < 0) return query;
        foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            query[key] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return query;
    }

    /// <summary>"GET /yahoo?code=... HTTP/1.1": the middle part. Reads only the request line (the headers aren't needed).</summary>
    public static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(length), ct);
            if (n == 0) break;
            length += n;
            if (Array.IndexOf(buffer, (byte)'\n', 0, length) >= 0) break;
        }
        var line = Encoding.ASCII.GetString(buffer, 0, length).Split('\n')[0].TrimEnd('\r');
        var parts = line.Split(' ');
        return parts.Length == 3 && parts[0] == "GET" ? parts[1] : null;
    }

    public static async Task RespondAsync(NetworkStream stream, HttpStatusCode status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, ct);
        await stream.WriteAsync(body, ct);
    }

    /// <summary>
    /// Waits for the browser to come back to <paramref name="path"/> with this sign-in's state, and hands over the
    /// connection unanswered, so the page it gets can depend on how the sign-in ends. Anything else that knocks (a
    /// favicon, a stale tab) gets a 404 and is ignored.
    /// </summary>
    public static async Task<(TcpClient Client, Dictionary<string, string> Query)> WaitAsync(TcpListener listener, string path, string state, CancellationToken ct)
    {
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            read.CancelAfter(TimeSpan.FromSeconds(10));
            string? target;
            try
            {
                target = await ReadRequestTargetAsync(client.GetStream(), read.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                client.Dispose();
                continue;
            }
            if (target is not null && ParseQuery(target, path) is { } query && query.GetValueOrDefault("state") == state) return (client, query);
            using (client) await RespondAsync(client.GetStream(), HttpStatusCode.NotFound, "", ct);
        }
    }
}
