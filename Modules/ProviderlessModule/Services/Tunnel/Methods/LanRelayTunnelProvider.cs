using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ProviderlessModule.Configuration;
using ProviderlessModule.Configuration.Tunnel;
using ProviderlessModule.Infrastructure.Interfaces;
using ProviderlessModule.Services.BrowserRtc;
using ProviderlessModule.Services.Lan;
using ProviderlessModule.Services.Tunnel.Provisioning;

namespace ProviderlessModule.Services.Tunnel.Methods;

/// <summary>
/// Tunnel through a clinic relay (Tools/lan-relay/relay.py). The node registers its clinic id with the relay (signed
/// with its provisioning key; the first key owns the id, and only from the clinic's own network).
/// Relay in tunnel mode: the node gets a certificate for its clinic address (its own key, signed by the relay's CA)
/// and keeps connections open to the relay; browsers' TLS connections come through them undecrypted
/// (<see cref="LanRelayTunnel"/>), so the node serves its stub and pages itself, like behind Cloudflare/ngrok.
/// Relay in signal mode: the node uploads its stub and answers browsers' WebRTC offers from a long poll.
/// The relay's clinic URL is reported like a tunnel URL (QR code, registry, P2P).
/// </summary>
public sealed class LanRelayTunnelProvider : ITunnelProvider, IDisposable
{
    private static readonly Regex LabelRegex = new("^[a-z0-9](?:[a-z0-9-]{1,30})[a-z0-9]$", RegexOptions.Compiled);

    private readonly IOptionsMonitor<LanRelaySettings> _settings;
    private readonly IOptionsMonitor<BrowserRtcSettings> _rtcSettings;
    private readonly BrowserRtcService _rtc;
    private readonly INodeProvisioningIdentity _identity;
    private readonly ILocalDataProvider _localData;
    private readonly IServer _server;
    private readonly ILogger<LanRelayTunnelProvider> _logger;
    private CancellationTokenSource? _loopCts;
    private LanRelayTunnel? _tunnel;
    private HttpClient? _http;
    private DateTime _lastPollOkUtc;

    public LanRelayTunnelProvider(
        IOptionsMonitor<LanRelaySettings> settings,
        IOptionsMonitor<BrowserRtcSettings> rtcSettings,
        BrowserRtcService rtc,
        INodeProvisioningIdentity identity,
        ILocalDataProvider localData,
        IServer server,
        ILogger<LanRelayTunnelProvider> logger)
    {
        _settings = settings;
        _rtcSettings = rtcSettings;
        _rtc = rtc;
        _identity = identity;
        _localData = localData;
        _server = server;
        _logger = logger;
    }

    public string Provider => TunnelProviderType.LanRelay;
    public string? CurrentUrl { get; private set; }
    public DateTime? LastStartTime { get; private set; }
    public string CurrentBinaryPath => string.Empty;
    public string DownloadUrl => string.Empty;
    public bool IsRunning => _loopCts is { IsCancellationRequested: false } &&
                             DateTime.UtcNow - (_tunnel?.LastOkUtc ?? _lastPollOkUtc) < TimeSpan.FromSeconds(90);

    public async Task<string> StartTunnelAsync(int localPort, string scheme = "https", CancellationToken ct = default)
    {
        await StopTunnelAsync();
        var cfg = _settings.CurrentValue;
        if (!Uri.TryCreate(cfg.RelayUrl?.Trim(), UriKind.Absolute, out var relay) || (relay.Scheme != "https" && relay.Scheme != "http"))
            throw new InvalidOperationException("LAN relay selected but its URL is not set (e.g. https://192.168.1.5:8443).");
        relay = new Uri(relay.GetLeftPart(UriPartial.Authority) + "/");

        string clinic = GetClinicLabel();
        string? directUrl = string.IsNullOrWhiteSpace(cfg.DirectUrl) ? GuessDirectUrl() : cfg.DirectUrl.Trim();
        var relayStun = new List<string> { $"stun:{relay.Host}:{cfg.RelayStunPort}" };

        _http?.Dispose();
        _http = PNodeSigner.CreateClient(cfg.CaFingerprint, TimeSpan.FromSeconds(70));

        var reg = await RegisterAsync(relay, clinic, directUrl, relayStun, ct);
        CurrentUrl = reg.Url;
        LastStartTime = DateTime.Now;
        _lastPollOkUtc = DateTime.UtcNow;

        var stun = relayStun.Concat(reg.Stun ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _loopCts = new CancellationTokenSource();

        if (reg.Tunnel)
        {
            string host = new Uri(reg.Url).Host;
            var cert = await LanRelayCertificate.EnsureAsync(host, csr => RequestCertificateAsync(relay, clinic, csr, ct));
            _rtc.ExtraStun = stun;
            StartPassThrough(relay, clinic, cert);
            _ = RenewLoopAsync(relay, clinic, host, cert, _loopCts.Token);
            _logger.LogInformation("[LAN relay] Clinic {Clinic} registered with {Relay}: browsers open {Url}, passed through encrypted to this node.",
                clinic, relay, reg.Url);
        }
        else
        {
            _ = PollLoopAsync(relay, clinic, directUrl, relayStun, stun, new Uri(reg.Url), _loopCts.Token);
            _logger.LogInformation("[LAN relay] Clinic {Clinic} registered with {Relay} (signal mode): browsers open {Url} (fallback {Direct}).",
                clinic, relay, reg.Url, directUrl ?? "none");
        }
        return reg.Url;
    }

    private void StartPassThrough(Uri relay, string clinic, System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
    {
        var cfg = _settings.CurrentValue;
        _tunnel?.Dispose();
        _tunnel = new LanRelayTunnel(relay, clinic, cfg.CaFingerprint, cfg.JoinKey, _identity, cert, () => _rtc.LocalAppBase,
            cfg.PoolSize, _logger);
        _tunnel.Start();
    }

    /// <summary>Checks the certificate daily; a renewed one replaces the pass-through connections.</summary>
    private async Task RenewLoopAsync(Uri relay, string clinic, string host,
        System.Security.Cryptography.X509Certificates.X509Certificate2 cert, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromHours(24), ct); } catch (OperationCanceledException) { return; }
            try
            {
                var fresh = await LanRelayCertificate.EnsureAsync(host, csr => RequestCertificateAsync(relay, clinic, csr, ct));
                if (fresh.Thumbprint != cert.Thumbprint)
                {
                    _logger.LogInformation("[LAN relay] Certificate for {Host} renewed until {Until:d}.", host, fresh.NotAfter);
                    cert = fresh;
                    StartPassThrough(relay, clinic, cert);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("[LAN relay] Renewing the certificate failed: {Message}", ex.Message);
            }
        }
    }

    private async Task<string> RequestCertificateAsync(Uri relay, string clinic, string csrPem, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { csr = csrPem });
        using var request = PNodeSigner.Create(_identity, HttpMethod.Post, new Uri(relay, $"/v1/nodes/{clinic}/cert"), body, _settings.CurrentValue.JoinKey);
        using var response = await _http!.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"LAN relay did not issue a certificate ({(int)response.StatusCode}): {ErrorOf(text)}");
        return JsonDocument.Parse(text).RootElement.GetProperty("chain").GetString()
               ?? throw new InvalidOperationException("LAN relay sent no certificate.");
    }

    public Task StopTunnelAsync()
    {
        try { _loopCts?.Cancel(); } catch (ObjectDisposedException) { }
        _loopCts = null;
        _tunnel?.Dispose();
        _tunnel = null;
        _rtc.ExtraStun = Array.Empty<string>();
        CurrentUrl = null;
        return Task.CompletedTask;
    }

    private async Task<RegisterResult> RegisterAsync(Uri relay, string clinic, string? directUrl, List<string> relayStun, CancellationToken ct)
    {
        var cfg = _settings.CurrentValue;
        var assets = new Dictionary<string, string>
        {
            ["stub.html"] = BrowserRtcAssets.StubHtml(_rtcSettings.CurrentValue, relayStun, directUrl),
            ["stub.js"] = BrowserRtcAssets.StubJs,
            ["sw.js"] = BrowserRtcAssets.ServiceWorkerJs,
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { clinic, lanUrl = directUrl, assets, version = BrowserRtcAssets.Version });
        using var request = PNodeSigner.Create(_identity, HttpMethod.Post, new Uri(relay, "/v1/nodes/register"), body, cfg.JoinKey);
        using var response = await _http!.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"LAN relay refused the registration ({(int)response.StatusCode}): {ErrorOf(text)}");
        var result = JsonSerializer.Deserialize<RegisterResult>(text);
        if (result == null || string.IsNullOrEmpty(result.Url)) throw new InvalidOperationException("LAN relay gave no clinic URL.");
        return result;
    }

    private async Task PollLoopAsync(Uri relay, string clinic, string? directUrl, List<string> relayStun, List<string> stun, Uri clinicUrl, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var pollUri = new Uri(relay, $"/v1/nodes/{clinic}/poll?wait=25");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var request = PNodeSigner.Create(_identity, HttpMethod.Get, pollUri, null, _settings.CurrentValue.JoinKey);
                using var response = await _http!.SendAsync(request, ct);
                string text = await response.Content.ReadAsStringAsync(ct);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // The relay restarted (it forgets uploaded stubs): register again
                    _logger.LogInformation("[LAN relay] Relay lost our registration ({Error}); registering again.", ErrorOf(text));
                    await RegisterAsync(relay, clinic, directUrl, relayStun, ct);
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"poll answered {(int)response.StatusCode}: {ErrorOf(text)}");

                _lastPollOkUtc = DateTime.UtcNow;
                delay = TimeSpan.FromSeconds(2);
                var poll = JsonSerializer.Deserialize<PollResult>(text);
                foreach (var offer in poll?.Offers ?? new List<RelayOffer>())
                    _ = AnswerAsync(relay, clinic, offer, clinicUrl, stun, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning("[LAN relay] {Message}; retrying in {Seconds} s.", ex.Message, (int)delay.TotalSeconds);
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    private async Task AnswerAsync(Uri relay, string clinic, RelayOffer offer, Uri clinicUrl, List<string> stun, CancellationToken ct)
    {
        object body;
        try
        {
            var result = await _rtc.AnswerAsync(offer.Sdp, clinicUrl.Authority, clinicUrl.Scheme, offer.Ip, ct, stun);
            body = result.Sdp != null ? new { id = offer.Id, sdp = result.Sdp } : new { id = offer.Id, error = result.Error };
        }
        catch (Exception ex)
        {
            body = new { id = offer.Id, error = "The node could not answer: " + ex.Message };
        }
        try
        {
            using var request = PNodeSigner.Create(_identity, HttpMethod.Post, new Uri(relay, $"/v1/nodes/{clinic}/answer"),
                JsonSerializer.SerializeToUtf8Bytes(body), _settings.CurrentValue.JoinKey);
            using var response = await _http!.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                _logger.LogInformation("[LAN relay] Answer to offer {Id} not taken ({Status}): the browser may have given up.", offer.Id, (int)response.StatusCode);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("[LAN relay] Sending the answer to offer {Id} failed: {Message}", offer.Id, ex.Message);
        }
    }

    private string GetClinicLabel()
    {
        string raw = _localData.GetEncryptedMachineHash() ?? string.Empty;
        string label = raw.Trim().Split('.')[0].ToLowerInvariant();
        if (!LabelRegex.IsMatch(label))
            throw new InvalidOperationException($"Clinic ID '{raw}' can't be used with the LAN relay (3-32 characters: a-z, 0-9, '-').");
        return label;
    }

    /// <summary>
    /// This node's address on the LAN (first non-loopback IPv4 of an interface that is up) with the port of a web
    /// server binding that listens beyond localhost. Null if the web server only listens on localhost.
    /// </summary>
    private string? GuessDirectUrl()
    {
        var addresses = _server.Features.Get<IServerAddressesFeature>()?.Addresses ?? Array.Empty<string>();
        Uri? binding = null;
        foreach (var a in addresses)
        {
            if (!Uri.TryCreate(a.Replace("://+", "://0.0.0.0").Replace("://*", "://0.0.0.0"), UriKind.Absolute, out var u)) continue;
            bool wildcard = u.Host is "0.0.0.0" or "[::]" or "::";
            bool lan = IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && !IPAddress.IsLoopback(ip);
            if (wildcard || lan) { binding = u; if (u.Scheme == "http") break; }
        }
        if (binding == null) return null;
        if (IPAddress.TryParse(binding.Host.Trim('[', ']'), out var bound) && !bound.Equals(IPAddress.Any) && !bound.Equals(IPAddress.IPv6Any))
            return $"{binding.Scheme}://{binding.Host}:{binding.Port}";

        var lanIp = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254."));
        return lanIp == null ? null : $"{binding.Scheme}://{lanIp}:{binding.Port}";
    }

    private static string ErrorOf(string json)
    {
        try { return JsonDocument.Parse(json).RootElement.GetProperty("error").GetString() ?? json; }
        catch { return json.Length > 200 ? json[..200] : json; }
    }

    public void Dispose()
    {
        try { _loopCts?.Cancel(); } catch { }
        _tunnel?.Dispose();
        _http?.Dispose();
    }

    private sealed class RegisterResult
    {
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("stun")] public List<string>? Stun { get; set; }
        [JsonPropertyName("tunnel")] public bool Tunnel { get; set; }
    }

    private sealed class PollResult
    {
        [JsonPropertyName("offers")] public List<RelayOffer>? Offers { get; set; }
    }

    private sealed class RelayOffer
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("sdp")] public string Sdp { get; set; } = "";
        [JsonPropertyName("ip")] public string? Ip { get; set; }
    }
}
