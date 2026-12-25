using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace ProviderlessModule.Services.Lan;

/// <summary>
/// Carries one browser connection (already decrypted on this node) into the node's own web server on loopback.
/// Responses are copied back untouched. Request heads are rewritten so the app sees the browser's address and that the
/// page was loaded over HTTPS: incoming X-Forwarded-*/Forwarded/X-PA-* headers are dropped and
/// X-Forwarded-For/X-Forwarded-Proto added (the forwarded-headers middleware trusts them from loopback).
/// Keep-alive, chunked uploads and WebSocket upgrades work; HTTP/2 is not offered.
/// </summary>
public static class HttpRelayPipe
{
    private const int MaxHead = 64 * 1024;

    private static readonly string[] DroppedPrefixes = { "x-forwarded-", "x-pa-" };
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "forwarded", "x-real-ip", "cf-connecting-ip", "true-client-ip",
    };

    public static async Task RunAsync(Stream browser, string clientIp, Uri app, CancellationToken ct)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(app.Host, app.Port, ct);
        Stream server = tcp.GetStream();
        if (app.Scheme == "https")
        {
            var tls = new SslStream(server, false, (_, _, _, _) => true);   // our own server on loopback
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, ct);
            server = tls;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var down = CopyAsync(server, browser, cts.Token);
        var up = RequestsAsync(new BufferedReader(browser), server, clientIp, cts.Token);
        await Task.WhenAny(down, up);
        cts.Cancel();
        try { await Task.WhenAll(down, up); } catch { }
        await server.DisposeAsync();
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, ct)) > 0)
            {
                await to.WriteAsync(buffer.AsMemory(0, n), ct);
                await to.FlushAsync(ct);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task RequestsAsync(BufferedReader browser, Stream server, string clientIp, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? head = await browser.ReadHeadAsync(MaxHead, ct);
                if (head == null) return;
                var (rewritten, contentLength, chunked, upgrade) = Rewrite(head, clientIp);
                await server.WriteAsync(Encoding.ASCII.GetBytes(rewritten), ct);

                if (upgrade)
                {
                    // WebSocket (or other upgrade): from here on both directions are raw
                    await browser.CopyRemainingAsync(server, ct);
                    return;
                }
                if (chunked) await browser.CopyChunkedAsync(server, ct);
                else if (contentLength > 0) await browser.CopyExactlyAsync(server, contentLength, ct);
                await server.FlushAsync(ct);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException) { }
    }

    internal static (string Head, long ContentLength, bool Chunked, bool Upgrade) Rewrite(string head, string clientIp)
    {
        var lines = head.Split("\r\n");
        var sb = new StringBuilder(head.Length + 96);
        sb.Append(lines[0]).Append("\r\n");
        long length = 0;
        bool chunked = false, upgrade = false;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) throw new InvalidDataException("bad header line");
            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (Dropped.Contains(name) || DroppedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && !long.TryParse(value, out length))
                throw new InvalidDataException("bad Content-Length");
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                chunked = true;
            if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) upgrade = true;
            sb.Append(line).Append("\r\n");
        }
        sb.Append("X-Forwarded-For: ").Append(clientIp).Append("\r\n");
        sb.Append("X-Forwarded-Proto: https\r\n\r\n");
        return (sb.ToString(), length, chunked, upgrade);
    }

    /// <summary>Reads request heads and bodies from the browser side with its own buffer.</summary>
    private sealed class BufferedReader
    {
        private readonly Stream _s;
        private readonly byte[] _buf = new byte[32 * 1024];
        private int _start, _end;

        public BufferedReader(Stream s) => _s = s;

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            if (_start > 0 && _start == _end) _start = _end = 0;
            if (_end == _buf.Length)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
                _end -= _start; _start = 0;
                if (_end == _buf.Length) throw new InvalidDataException("line too long");
            }
            int n = await _s.ReadAsync(_buf.AsMemory(_end), ct);
            if (n <= 0) return false;
            _end += n;
            return true;
        }

        public async Task<string?> ReadHeadAsync(int max, CancellationToken ct)
        {
            var head = new StringBuilder();
            while (true)
            {
                for (int i = _start; i < _end; i++)
                {
                    head.Append((char)_buf[i]);
                    if (head.Length >= 4 && _buf[i] == '\n' && head[^2] == '\r' && head[^3] == '\n' && head[^4] == '\r')
                    {
                        _start = i + 1;
                        return head.ToString(0, head.Length - 4);
                    }
                    // Tolerate blank lines between requests
                    if (head.Length == 2 && head[0] == '\r' && head[1] == '\n') head.Clear();
                }
                _start = _end;
                if (head.Length > max) throw new InvalidDataException("request head too large");
                if (!await FillAsync(ct)) return null;
            }
        }

        private async Task<string> ReadLineAsync(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (true)
            {
                for (int i = _start; i < _end; i++)
                {
                    line.Append((char)_buf[i]);
                    if (_buf[i] == '\n') { _start = i + 1; return line.ToString(); }
                    if (line.Length > 8192) throw new InvalidDataException("chunk line too long");
                }
                _start = _end;
                if (!await FillAsync(ct)) throw new IOException("closed");
            }
        }

        public async Task CopyExactlyAsync(Stream to, long count, CancellationToken ct)
        {
            while (count > 0)
            {
                if (_start == _end && !await FillAsync(ct)) throw new IOException("closed");
                int n = (int)Math.Min(count, _end - _start);
                await to.WriteAsync(_buf.AsMemory(_start, n), ct);
                _start += n; count -= n;
            }
        }

        public async Task CopyChunkedAsync(Stream to, CancellationToken ct)
        {
            while (true)
            {
                string sizeLine = await ReadLineAsync(ct);
                await to.WriteAsync(Encoding.ASCII.GetBytes(sizeLine), ct);
                string hex = sizeLine.Split(';')[0].Trim();
                long size = Convert.ToInt64(hex, 16);
                if (size == 0)
                {
                    // Trailers, up to the empty line
                    while (true)
                    {
                        string t = await ReadLineAsync(ct);
                        await to.WriteAsync(Encoding.ASCII.GetBytes(t), ct);
                        if (t == "\r\n" || t == "\n") return;
                    }
                }
                await CopyExactlyAsync(to, size + 2, ct);   // data + CRLF
            }
        }

        public async Task CopyRemainingAsync(Stream to, CancellationToken ct)
        {
            if (_end > _start) { await to.WriteAsync(_buf.AsMemory(_start, _end - _start), ct); _start = _end; }
            await to.FlushAsync(ct);
            await CopyAsync(_s, to, ct);
        }
    }
}
