using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Microsoft.Extensions.Logging;

using ProviderlessModule.Services.Tunnel.Provisioning;

namespace ProviderlessModule.Services.Lan;

/// <summary>
/// Keeps a few outbound connections open to the relay (like the cloudflared/ngrok agents). When a browser connects to
/// this clinic's address, the relay hands its raw TLS bytes over one of them; TLS ends here, with this node's own key,
/// and the decrypted requests go to the node's web server (<see cref="HttpRelayPipe"/>). The relay sees only
/// encrypted bytes. Each used connection is replaced at once; idle ones answer the relay's keepalive pings.
/// </summary>
public sealed class LanRelayTunnel : IDisposable
{
    private readonly Uri _relay;
    private readonly string _clinic;
    private readonly string? _pin;
    private readonly string? _joinKey;
    private readonly INodeProvisioningIdentity _identity;
    private readonly X509Certificate2 _cert;
    private readonly Func<Uri?> _appBase;
    private readonly int _poolSize;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _changed = new(0);
    private readonly CancellationTokenSource _cts = new();
    private int _idle, _connecting, _active, _failures;

    public LanRelayTunnel(Uri relay, string clinic, string? caFingerprint, string? joinKey, INodeProvisioningIdentity identity,
        X509Certificate2 cert, Func<Uri?> appBase, int poolSize, ILogger logger)
    {
        _relay = relay;
        _clinic = clinic;
        _pin = string.IsNullOrWhiteSpace(caFingerprint) ? null : caFingerprint.Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();
        _joinKey = joinKey;
        _identity = identity;
        _cert = cert;
        _appBase = appBase;
        _poolSize = Math.Clamp(poolSize, 1, 32);
        _logger = logger;
    }

    /// <summary>Last time the relay accepted or pinged one of our connections.</summary>
    public DateTime LastOkUtc { get; private set; } = DateTime.UtcNow;

    public int Idle => _idle;
    public int Active => _active;

    public void Start() => _ = SuperviseAsync(_cts.Token);

    private async Task SuperviseAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            while (Volatile.Read(ref _idle) + Volatile.Read(ref _connecting) < _poolSize && !ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref _connecting);
                _ = AttachAsync(ct);
            }
            try { await _changed.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { break; }
            // Back off while the relay keeps refusing or is unreachable
            int failures = Volatile.Read(ref _failures);
            if (failures > 0)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * failures)), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task AttachAsync(CancellationToken ct)
    {
        bool connecting = true, idle = false;
        SslStream? tls = null;
        TcpClient? tcp = null;
        try
        {
            tcp = new TcpClient { NoDelay = true };
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await tcp.ConnectAsync(_relay.Host, _relay.Port, connectCts.Token);
                tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                Stream stream = tcp.GetStream();
                if (_relay.Scheme == "https")
                {
                    tls = new SslStream(stream, false, ValidateRelay);
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = _relay.Host }, connectCts.Token);
                    stream = tls;
                }
                await SendAttachAsync(stream, connectCts.Token);
                string status = await ReadHeadAsync(stream, connectCts.Token);
                if (!status.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                    throw new InvalidOperationException("relay refused the connection: " + status.Split("\r\n")[0]);
            }
            Stream relayStream = (Stream?)tls ?? tcp.GetStream();

            connecting = false; Interlocked.Decrement(ref _connecting);
            idle = true; Interlocked.Increment(ref _idle);
            Interlocked.Exchange(ref _failures, 0);
            LastOkUtc = DateTime.UtcNow;

            // Idle: answer pings until a browser connection comes
            string? clientIp = null;
            while (!ct.IsCancellationRequested)
            {
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idleCts.CancelAfter(TimeSpan.FromSeconds(70));   // the relay pings every 25 s
                string line = await ReadLineAsync(relayStream, idleCts.Token);
                if (line == "P")
                {
                    await relayStream.WriteAsync(Encoding.ASCII.GetBytes("p\n"), ct);
                    await relayStream.FlushAsync(ct);
                    LastOkUtc = DateTime.UtcNow;
                    continue;
                }
                if (line.StartsWith("C ", StringComparison.Ordinal)) { clientIp = line[2..].Trim(); break; }
                throw new InvalidDataException("unexpected line from relay: " + line);
            }
            if (clientIp == null) return;

            idle = false; Interlocked.Decrement(ref _idle);
            Interlocked.Increment(ref _active);
            _changed.Release();   // open a replacement now
            try
            {
                await ServeBrowserAsync(relayStream, clientIp, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (connecting)
            {
                int n = Interlocked.Increment(ref _failures);
                if (n == 1 || n % 10 == 0)
                    _logger.LogWarning("[LAN relay] Connecting to the relay for pass-through failed: {Message}", ex.Message);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (connecting) Interlocked.Decrement(ref _connecting);
            if (idle) Interlocked.Decrement(ref _idle);
            tls?.Dispose();
            tcp?.Dispose();
            _changed.Release();
        }
    }

    private async Task ServeBrowserAsync(Stream relayStream, string clientIp, CancellationToken ct)
    {
        var app = _appBase();
        if (app == null) return;
        using var browser = new SslStream(relayStream, leaveInnerStreamOpen: true);
        using (var hs = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            hs.CancelAfter(TimeSpan.FromSeconds(15));
            await browser.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _cert,
                ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                ClientCertificateRequired = false,
            }, hs.Token);
        }
        await HttpRelayPipe.RunAsync(browser, clientIp, app, ct);
    }

    private async Task SendAttachAsync(Stream stream, CancellationToken ct)
    {
        var uri = new Uri(_relay, $"/v1/nodes/{_clinic}/attach");
        using var request = PNodeSigner.Create(_identity, HttpMethod.Post, uri, Array.Empty<byte>(), _joinKey);
        var sb = new StringBuilder();
        sb.Append("POST ").Append(uri.AbsolutePath).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(uri.Authority).Append("\r\n");
        foreach (var h in request.Headers)
            sb.Append(h.Key).Append(": ").Append(string.Join(",", h.Value)).Append("\r\n");
        sb.Append("Content-Length: 0\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<string> ReadHeadAsync(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await s.ReadAsync(one, ct) <= 0) throw new IOException("relay closed the connection");
            sb.Append((char)one[0]);
            if (sb.Length > 8192) throw new InvalidDataException("relay response too long");
        }
        string head = sb.ToString();
        // An error body (JSON) helps the log
        int cl = head.IndexOf("Content-Length:", StringComparison.OrdinalIgnoreCase);
        if (!head.StartsWith("HTTP/1.1 200") && cl >= 0 && int.TryParse(head[(cl + 15)..].Split("\r\n")[0].Trim(), out int len) && len is > 0 and < 4096)
        {
            var body = new byte[len];
            int got = 0;
            while (got < len) { int n = await s.ReadAsync(body.AsMemory(got), ct); if (n <= 0) break; got += n; }
            head = head.TrimEnd() + " " + Encoding.UTF8.GetString(body, 0, got);
        }
        return head;
    }

    private static async Task<string> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(one, ct) <= 0) throw new IOException("relay closed the connection");
            if (one[0] == '\n') return sb.ToString();
            sb.Append((char)one[0]);
            if (sb.Length > 256) throw new InvalidDataException("relay line too long");
        }
    }

    private bool ValidateRelay(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (_pin == null) return true;
        if (chain == null) return false;
        foreach (var element in chain.ChainElements)
            if (Convert.ToHexString(SHA256.HashData(element.Certificate.RawData)) == _pin) return true;
        return false;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}
