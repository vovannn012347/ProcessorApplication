using System.Collections.Concurrent;
using System.Net;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ProviderlessModule.Configuration;

using SIPSorcery.Net;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// Answers browsers' WebRTC offers and keeps their sessions. Each session's data channel carries the app's
/// requests (see <see cref="BrowserRtcSession"/>). Sessions whose connection failed, closed or stayed
/// disconnected are dropped by a background sweep.
/// </summary>
public sealed class BrowserRtcService : BackgroundService
{
    private readonly IOptionsMonitor<BrowserRtcSettings> _settings;
    private readonly IServer _server;
    private readonly ILogger<BrowserRtcService> _logger;
    private readonly ConcurrentDictionary<Guid, BrowserRtcSession> _sessions = new();
    private readonly object _bridgeLock = new();
    private BrowserRtcBridge? _bridge;

    /// <summary>Per-run secret on loopback requests from the data channel bridge.</summary>
    public string BridgeSecret { get; } = BrowserRtcBridge.NewSecret();

    public int SessionCount => _sessions.Count;

    public BrowserRtcService(IOptionsMonitor<BrowserRtcSettings> settings, IServer server, ILogger<BrowserRtcService> logger)
    {
        _settings = settings;
        _server = server;
        _logger = logger;
    }

    public sealed record AnswerResult(int Status, string? Sdp, string? Error);

    /// <summary>STUN servers added to the configured ones while a tunnel provides its own (the LAN relay's).</summary>
    public IReadOnlyList<string> ExtraStun { get; set; } = Array.Empty<string>();

    /// <summary>Loopback base address of this node's web server, once Kestrel has started.</summary>
    public Uri? LocalAppBase { get { GetBridge(); return _localBase; } }
    private Uri? _localBase;

    /// <summary>
    /// Takes a browser's offer (with all its ICE candidates: the stub waits for gathering) and returns our answer,
    /// with the candidates we gathered within IceGatherTimeoutMs.
    /// </summary>
    /// <param name="extraStun">STUN servers to use besides the configured ones (a LAN relay's own).</param>
    public async Task<AnswerResult> AnswerAsync(string offerSdp, string host, string scheme, string? clientIp, CancellationToken ct,
        IEnumerable<string>? extraStun = null)
    {
        var cfg = _settings.CurrentValue;
        if (!cfg.Enabled) return new AnswerResult(404, null, "Browser WebRTC access is turned off on this node.");
        if (_sessions.Count >= Math.Max(1, cfg.MaxSessions))
        {
            // Make room from attempts whose channel never opened (a browser retrying while the node was away)
            var stale = _sessions.Values.Where(s => !s.IsChannelOpen && DateTime.UtcNow - s.CreatedUtc > TimeSpan.FromSeconds(cfg.ConnectTimeoutSeconds + 3))
                .OrderBy(s => s.CreatedUtc).FirstOrDefault();
            if (stale != null) Drop(stale.Id, "replaced by a new attempt");
        }
        if (_sessions.Count >= Math.Max(1, cfg.MaxSessions))
            return new AnswerResult(503, null, $"Too many browser connections ({_sessions.Count}).");

        extraStun ??= ExtraStun;
        var bridge = GetBridge();
        if (bridge == null) return new AnswerResult(503, null, "The node's web server address is not known yet.");

        var rtcConfig = new RTCConfiguration
        {
            iceServers = (extraStun ?? Enumerable.Empty<string>()).Concat(cfg.StunServers ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(s => new RTCIceServer { urls = s }).ToList()
        };
        var pc = new RTCPeerConnection(rtcConfig);
        var session = new BrowserRtcSession(pc, bridge, host, scheme, clientIp, _logger);

        pc.onconnectionstatechange += state =>
        {
            _logger.LogInformation("[Browser RTC] Session {Id}: connection {State}.", session.Id, state);
            if (state == RTCPeerConnectionState.connected) session.DisconnectedSinceUtc = null;
            else if (state == RTCPeerConnectionState.disconnected) session.DisconnectedSinceUtc ??= DateTime.UtcNow;
            else if (state == RTCPeerConnectionState.failed || state == RTCPeerConnectionState.closed) Drop(session.Id, state.ToString());
        };

        try
        {
            var set = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offerSdp });
            if (set != SetDescriptionResultEnum.OK)
            {
                session.Dispose();
                return new AnswerResult(400, null, $"The offer was not accepted ({set}).");
            }

            // Our server-reflexive candidates (from STUN) take a moment; without them a browser behind another NAT
            // can only reach us if its own checks open the way.
            await WaitForGatheringAsync(pc, TimeSpan.FromMilliseconds(Math.Clamp(cfg.IceGatherTimeoutMs, 0, 10000)), ct);

            var answer = pc.createAnswer(null);
            await pc.setLocalDescription(answer);

            _sessions[session.Id] = session;
            _logger.LogInformation("[Browser RTC] Session {Id}: answered an offer for {Host} (client {Ip}); {Count} session(s).",
                session.Id, host, clientIp ?? "?", _sessions.Count);
            return new AnswerResult(200, answer.sdp, null);
        }
        catch (Exception ex)
        {
            session.Dispose();
            _logger.LogWarning(ex, "[Browser RTC] Answering a browser offer failed.");
            return new AnswerResult(500, null, "The node could not answer the offer.");
        }
    }

    private static async Task WaitForGatheringAsync(RTCPeerConnection pc, TimeSpan timeout, CancellationToken ct)
    {
        if (pc.iceGatheringState == RTCIceGatheringState.complete || timeout <= TimeSpan.Zero) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(RTCIceGatheringState s) { if (s == RTCIceGatheringState.complete) done.TrySetResult(); }
        pc.onicegatheringstatechange += Handler;
        try
        {
            if (pc.iceGatheringState == RTCIceGatheringState.complete) return;
            await Task.WhenAny(done.Task, Task.Delay(timeout, ct));
        }
        finally { pc.onicegatheringstatechange -= Handler; }
    }

    private void Drop(Guid id, string why)
    {
        if (_sessions.TryRemove(id, out var s))
        {
            _logger.LogInformation("[Browser RTC] Session {Id} closed ({Why}); {Count} session(s) left.", id, why, _sessions.Count);
            s.Dispose();
        }
    }

    /// <summary>The loopback base address of this node's web server (from Kestrel's bound addresses).</summary>
    private BrowserRtcBridge? GetBridge()
    {
        if (_bridge != null) return _bridge;
        lock (_bridgeLock)
        {
            if (_bridge != null) return _bridge;
            var addresses = _server.Features.Get<IServerAddressesFeature>()?.Addresses ?? Array.Empty<string>();
            Uri? best = null;
            foreach (var a in addresses)
            {
                if (!Uri.TryCreate(a.Replace("://+", "://localhost").Replace("://*", "://localhost"), UriKind.Absolute, out var u)) continue;
                string host = u.Host;
                if (host is "localhost" or "0.0.0.0" or "[::]" or "::") host = "127.0.0.1";
                else if (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))) host = "127.0.0.1";
                var candidate = new UriBuilder(u.Scheme, host, u.Port).Uri;
                if (best == null || (best.Scheme == "https" && candidate.Scheme == "http")) best = candidate;
            }
            if (best == null) return null;
            _localBase = best;
            _bridge = new BrowserRtcBridge(best, BridgeSecret);
            _logger.LogInformation("[Browser RTC] Requests from browser data channels go to {Base}.", best);
            return _bridge;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) { break; }

            var now = DateTime.UtcNow;
            foreach (var s in _sessions.Values.ToList())
            {
                // Disconnected for a while (ICE may still recover in the first seconds), never opened its channel,
                // or silent for long (the stub pings every 15 s)
                if (s.DisconnectedSinceUtc is DateTime since && now - since > TimeSpan.FromSeconds(20)) Drop(s.Id, "disconnected");
                else if (!s.IsChannelOpen && now - s.CreatedUtc > TimeSpan.FromSeconds(60)) Drop(s.Id, "data channel never opened");
                else if (now - s.LastActivityUtc > TimeSpan.FromSeconds(90) && s.ActiveStreams == 0) Drop(s.Id, "silent");
            }
        }
        foreach (var id in _sessions.Keys.ToList()) Drop(id, "shutdown");
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var id in _sessions.Keys.ToList()) Drop(id, "dispose");
        _bridge?.Dispose();
    }
}
