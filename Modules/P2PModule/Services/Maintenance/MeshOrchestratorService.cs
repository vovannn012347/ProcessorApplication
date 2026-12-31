// [full-implementation]
using System;
using Common.Code;
using System.Linq;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Infrastructure;
using P2PModule.Interfaces;
using P2PModule.Models;
using P2PModule.Services.Connection;
using P2PModule.Services.Discovery;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PModule.Services.Maintenance;

/// <summary>
/// Background worker that maintains the partial-mesh topology.
/// Ensures connection to trackers and promoted nodes to prevent graph severance.
/// Bridges low-latency topology enforcement with deep-scheduled mesh maintenance.
/// </summary>
public class MeshOrchestratorService : BackgroundService
{
    private readonly ILogger<MeshOrchestratorService> _logger;
    private readonly IOptionsMonitor<P2PSettings> _generalSettings;
    private readonly IMeshManagementService _management;
    private readonly IPeerConnectionManager _connectionManager;
    private readonly IPeerTracker _peerService;
    private readonly IConsensusStore _store;
    private readonly IRatingService _ratingService;
    private readonly INodeIdentityService _identity;

    private DateTime _lastDeepMaintenanceTime = DateTime.MinValue;
    private readonly TimeSpan _deepMaintenanceInterval = TimeSpan.FromMinutes(5);

    public MeshOrchestratorService(
        ILogger<MeshOrchestratorService> logger,
        IOptionsMonitor<P2PSettings> settings,
        IMeshManagementService management,
        IPeerConnectionManager connectionManager,
        IPeerTracker peerService,
        IConsensusStore store,
        IRatingService ratingService,
        INodeIdentityService identity)
    {
        _identity = identity;
        _store = store;
        _peerService = peerService;
        _management = management;
        _connectionManager = connectionManager;
        _ratingService = ratingService;
        _generalSettings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("[P2P Mesh] Orchestrator waiting {Sec}s for system stabilization...", _generalSettings.CurrentValue.StartupDelaySeconds);
        
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(_generalSettings.CurrentValue.StartupDelaySeconds), stoppingToken);

            await _peerService.InitializeAsync();
            // Parallel High-Frequency Ping loop task to prevent tunnel dropping and keep nat mappings open
            _ = StartPeriodicPingLoopAsync(stoppingToken);

            // Synchronize our maintenance tracking baseline to current clock right after warmup drops out
            //_lastDeepMaintenanceTime = DateTime.UtcNow;
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[P2P Mesh] Orchestrator execution canceled during initialization warmup.");
            return;
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "[P2P Mesh] Fatal error during cold boot initialization.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTime.UtcNow;

            try
            {
                // 1. Run low-latency watchdog tasks (Relay/Reputation Pruning)
                await EnforceTopologyWatchdogAsync();

                // 1b. Close links that were opened for a session / delta / pull and are not mesh slots (every 30 s;
                // deep maintenance runs only every 5 minutes, which can fall inside the next session every time)
                if (now - _lastTrimTime >= TimeSpan.FromSeconds(30))
                {
                    _lastTrimTime = now;
                    await _management.TrimExtraLinksAsync();
                }

                // 2. Run heavier scheduled maintenance tasks periodically (every 5 minutes)
                if (now - _lastDeepMaintenanceTime >= _deepMaintenanceInterval)
                {
                    await PerformDeepMeshMaintenanceAsync(stoppingToken);
                    _lastDeepMaintenanceTime = now;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[P2P Mesh] Exception caught during main background maintenance tick.");
            }

            // Run orchestrator loop on heartbeat intervals (typically 30 seconds)
            var heartbeatInterval = _generalSettings.CurrentValue.TopologyMaintenannceIntervalMs > 0
                ? _generalSettings.CurrentValue.TopologyMaintenannceIntervalMs
                : 30000;

            await Task.Delay(TimeSpan.FromMilliseconds(heartbeatInterval), stoppingToken);
        }
    }

    /// <summary>
    /// High frequency ping loop that keeps connections alive and healthy.
    /// </summary>
    private async Task StartPeriodicPingLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _identity.EnsureKeysForToday();
                await _management.PingNodesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "[P2P Mesh] Keep-alive ping iteration skipped or failed.");
            }

            // Ping every 15 seconds to stay ahead of NAT/tunnel drop limits and idle watchdogs
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    /// <summary>
    /// Checks active connection states, drops connections with bankrupt trust scores,
    /// and closes relayed links that never complete their handshake.
    /// </summary>
    private async Task EnforceTopologyWatchdogAsync()
    {
        var activeConnections = _connectionManager.GetActiveConnections().ToList();
        var now = DateTime.UtcNow;

        var handshakeDeadline = _generalSettings.CurrentValue.MaxRelayInactivitySeconds > 0
            ? _generalSettings.CurrentValue.MaxRelayInactivitySeconds
            : 45;

        var maxDirectInactivity = _generalSettings.CurrentValue.ActiveNodeSecondsBackupPeriod > 0
            ? _generalSettings.CurrentValue.ActiveNodeSecondsBackupPeriod
            : 300; // default to 5 minutes of total silence before kick

        // Heartbeats run side by side, one task per link. They used to run one after another in this loop: a slow
        // link (5 s ping, channel restart, 10-15 s patient ping) held up the checks of every other link behind it,
        // so on a busy node a whole round of heartbeats could take minutes.
        var heartbeats = new List<Task>();
        // Only the links we care for (mesh slots: a tracker + the oldest outbound links) are heartbeated and re-dialled
        // when they fail. Links opened for consensus, deltas or pulls are also "outbound", and heartbeating all of
        // them (10+ per node on a 20-node run) put a ping on every busy link and re-dialled the ones that answered
        // late. Those links close by themselves: ICE notices a dead peer, the inactivity watchdog an idle one.
        var caredFor = _management.GetCaredForNodeIds();
        foreach (var conn in activeConnections)
        {
            var peer = _peerService.GetPeer(conn.NodeId);

            // Reputation-based connection drop guard
            if (peer != null && !_ratingService.IsConnectivityValid(peer.Identity.NodeId, applyOverrides: true))
            {
                await _connectionManager.KillConnectionAsync(conn.NodeId, "Reputation bankruptcy / block");
                continue;
            }

            // "temporary" = an incoming link set up through relayed signalling, not yet through its handshake.
            // - handshaked: it is an ordinary inbound link now (the handshake added "inbound"); the mark goes at once.
            //   Whether it stays is the dialling side's call (it trims links that are not its mesh slots).
            // - not handshaked within MaxRelayInactivitySeconds of being opened: closed. (This used to be an idle
            //   timer, but gossip refreshes the activity of every handshaked link, so it never fired after the handshake.)
            if (conn.ConnectionTypes.Contains("temporary"))
            {
                if (conn.IsHandshaked)
                {
                    conn.ConnectionTypes.Remove("temporary");
                    if (!conn.ConnectionTypes.Contains("outbound")) conn.ConnectionTypes.Add("inbound");
                }
                else if ((now - conn.ConnectedAt).TotalSeconds >= handshakeDeadline)
                {
                    await _connectionManager.KillConnectionAsync(conn.NodeId, $"relayed link not handshaked within {handshakeDeadline} s");
                    continue;
                }
            }

            // attempt reconnections
            if(conn.ConnectionTypes.Contains("outbound") && caredFor.Contains(conn.NodeId))
            heartbeats.Add(Task.Run(async () =>
            {
              try
              {
                var isalive = await _management.SendHeartbeatAsync(conn.NodeId);
                if (!isalive && _connectionManager.HeardFromRecently(conn.NodeId, TimeSpan.FromSeconds(20)))
                {
                    // The ping answer is stuck behind other traffic on the same channel (swap chunks, deltas, pulls:
                    // ping round trips went from 1 ms to 7 s during a 20-node consensus), but the node IS talking to
                    // us. Restarting the channel or dropping the link here threw away working connections by the
                    // hundred (219 drops in one run) and stalled the consensus. A link that carries traffic is alive.
                    _logger.LogInformation("[P2P Mesh Management] Heartbeat to {NodeId} was slow, but it sent us data in the last 20 s: link kept.", conn.NodeId);
                    isalive = true;
                }
                if (!isalive)
                {
                    // One slow answer (busy node, consensus traffic) is not a dead link. Re-dialing a link that is
                    // still up on the other side replaces our connection and kills theirs - which then fails ITS
                    // heartbeat and re-dials us: the links kept flapping for minutes. Ask once more, more patiently.
                    // First step: the peer connection may be fine and only the control channel stuck. Open a new
                    // channel on the same connection (the other node switches to it when it arrives), then ask again.
                    bool channelRestarted = await _connectionManager.RestartControlChannelAsync(conn.NodeId);
                    isalive = await _management.SendHeartbeatAsync(conn.NodeId, timeoutSeconds: channelRestarted ? 10 : 15);
                }
                if (!isalive && conn.PeerConnection?.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected &&
                    _connectionManager.HeardFromRecently(conn.NodeId, TimeSpan.FromSeconds(60)))
                {
                    // Both pings timed out, but the WebRTC connection itself is up (ICE checks pass) and the node sent us
                    // something within the last minute - typically the late answer to an earlier ping (20-node runs:
                    // answers came 15-33 s late, queued behind consensus data on the same ordered channel). That is a
                    // congested link, not a dead one: dropping it only adds a re-dial and a handshake to the queue.
                    _logger.LogInformation("[P2P Mesh Management] Heartbeat to {NodeId} timed out twice, but the connection is up and it sent us data within 60 s: link kept (congested, not dead).", conn.NodeId);
                    isalive = true;
                }
                if (!isalive)
                {
                    // Heartbeats failed twice (normal + patient): the connection is dropped, not kept, and the
                    // two nodes agree on who dials the single new one (smaller id; see RecoverDeadLinkAsync).
                    _logger.LogWarning("[P2P Mesh Management] Link heartbeat failed for {NodeId}. Dropping the connection and reconnecting.", conn.NodeId);

                    if (peer != null)
                    {
                        var endpoints = peer.Identity.SignalingEndpoints.ToArray();
                        var deadNodeId = conn.NodeId;
                        _ = Task.Run(() => _connectionManager.RecoverDeadLinkAsync(deadNodeId, endpoints));
                    }
                    else
                    {
                        await _connectionManager.KillConnectionAsync(conn.NodeId, "heartbeats failed");
                    }
                }
                await _management.CheckEndpointsALiveAsync(conn.NodeId);
              }
              catch (Exception ex)
              {
                _logger.LogWarning(ex, "[P2P Mesh Management] Heartbeat check of {NodeId} failed.", conn.NodeId);
              }
            }));

            // Direct active connection inactivity watchdog
            if (conn.ConnectionTypes.Contains("outbound") || conn.ConnectionTypes.Contains("inbound"))
            {
                if ((now - conn.LastActivity).TotalSeconds >= maxDirectInactivity)
                {
                    //no pings whatsoever
                    _logger.LogWarning("[P2P Mesh] Direct connection inactive for {Sec}s. Terminating connection with {NodeId}.",
                        (now - conn.LastActivity).TotalSeconds, conn.NodeId);

                    await _connectionManager.KillConnectionAsync(conn.NodeId, "Direct connection idle inactivity watchdog timeout");

                }
            }
        }
        await Task.WhenAll(heartbeats);
    }

    /// <summary>
    /// Executes fine-grained scheduled peer discovery, partition rotation, and dirty memory sync writebacks.
    /// </summary>
    private DateTime _lastTrimTime = DateTime.UtcNow;

    private async Task PerformDeepMeshMaintenanceAsync(CancellationToken stoppingToken)
    {
        _logger.LogDebug("[P2P Mesh] Running scheduled deep topology maintenance...");

        var activeNodes = _peerService.GetLastSeenNodes(PeerTracker.DefaultNodeComparer).ToList();

        // Check if our tracking databases are totally blind
        if (!activeNodes.Any())
        {
            _logger.LogInformation("[P2P Mesh] No known active peers. Triggering Seed Tracker discovery pass...");

            // Bootstrap execution occurs right here!
            await BootstrapFromSeedTrackersAsync(stoppingToken);

            // Re-evaluate known peers cache following bootstrap injection pass
            activeNodes = _peerService.GetLastSeenNodes(PeerTracker.DefaultNodeComparer).ToList();
        }

        // 1. Maintain active outbound connections to satisfy mesh targets
        if (!activeNodes.Any())
        {
            _logger.LogInformation("[P2P Mesh] No known active peers. Performing initial discovery handshakes.");
            await _management.PerformInitialHandshakeAsync();
        }
        else
        {
            // Execute dynamic liveness audits and connection maintenance loops
            await _management.MaintainOutboundConnectionsAsync();
        }

        // 2. Check if the current daily consensus partition is outdated (Calendar date drift)
        if (_store.IsOutdated())
        {
            _logger.LogInformation("[P2P Mesh] Today's daily consensus partition is outdated. Swapping to current sharded index...");
            await _management.DiscoverNewConsensus();
        }

        // 3. Deferred Writeback: Periodically persist pending dirty memory updates to sharded storage
        _logger.LogDebug("[P2P Mesh] Persisting deferred memory index structures to disk.");
        await _peerService.FlushPendingUpdatesToDiskAsync();
    }


    private async Task BootstrapFromSeedTrackersAsync(CancellationToken ct)
    {
        var currentConfig = _generalSettings.CurrentValue;
        if (currentConfig.SeedEndpoints == null || !currentConfig.SeedEndpoints.Any())
        {
            _logger.LogWarning("[P2P Bootstrap] No initial SeedTrackers defined in settings.");
            return;
        }

        // Grab our current known nodes to verify address overlap prior to making network queries
        var existingPeers = _peerService.GetLastSeenNodes(PeerTracker.DefaultNodeComparer).ToList();

        using var client = new HttpClient(P2PModule.Infrastructure.LanCertificatePolicy.CreateHandler());
        client.Timeout = TimeSpan.FromSeconds(currentConfig.HttpTimeoutSeconds);

        foreach (var trackerEndpointUrl in currentConfig.SeedEndpoints)
        {
            if (string.IsNullOrWhiteSpace(trackerEndpointUrl)) continue;

            string normalizedBase = trackerEndpointUrl.Trim().TrimEnd('/');

            // DEDUPLICATION CHECK 1: Skip if we are already tracking this endpoint. Advertised endpoints are
            // stored without a scheme ("host:port"), seeds may have one ("http://host:port"), so compare without it.
            string seedAuthority = StripScheme(normalizedBase);
            bool isAlreadyRegistered = existingPeers.Any(p => p.Identity.SignalingEndpoints
                .Any(e => string.Equals(StripScheme(e.Trim().TrimEnd('/')), seedAuthority, StringComparison.OrdinalIgnoreCase)));

            if (isAlreadyRegistered)
            {
                _logger.LogDebug("[P2P Bootstrap] Skipping tracker URL probe: {Url} is already an active peer.", normalizedBase);
                continue;
            }

            string discoveryUrl = $"{normalizedBase}/p2p/identity";
            _logger.LogInformation("[P2P Bootstrap] Probing new seed tracker entry point: {Url}", discoveryUrl);

            try
            {
                // GetHttpAsync accepts seeds with or without a scheme (tries https, then http), like the
                // endpoint pings do. A plain GetAsync threw "invalid request URI" for scheme-less seeds such as
                // a tunnel hostname copied from the endpoints list.
                using var response = await client.GetHttpAsync(discoveryUrl, ct: ct);
                if (response == null)
                {
                    _logger.LogWarning("[P2P Bootstrap] Seed tracker {Url} not reachable over https or http (or returned an error status).",
                        discoveryUrl);
                    continue;
                }
                normalizedBase = response.RequestMessage?.RequestUri?.GetLeftPart(UriPartial.Authority) ?? normalizedBase;

                var identityData = await response.Content.ReadFromJsonAsync<PeerImmutableData>(cancellationToken: ct);
                if (identityData == null || string.IsNullOrEmpty(identityData.NodeId))
                {
                    _logger.LogWarning("[P2P Bootstrap] Received empty or corrupted identity payload from {Url}", discoveryUrl);
                    continue;
                }

                // Handoff to our safe trust validation and ingestion routine
                await IngestIdentitySafelyAsync(identityData, normalizedBase);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[P2P Bootstrap] Failed communicating with seed endpoint line: {Url}", discoveryUrl);
            }
        }
    }
    private static string StripScheme(string endpoint)
    {
        int index = endpoint.IndexOf("://", StringComparison.Ordinal);
        return index >= 0 ? endpoint.Substring(index + 3) : endpoint;
    }

    private async Task IngestIdentitySafelyAsync(PeerImmutableData incomingData, string sourceUrl)
    {
        if (incomingData == null || string.IsNullOrEmpty(incomingData.NodeId)) return;

        // Target current active epoch (historic: false) to prevent overwriting past finalized consensus records
        var existingPeer = _peerService.GetPeer(incomingData.NodeId, historic: false);

        if (existingPeer == null)
        {
            // Cryptographic Guard: Verify signature attached to identity metadata packet
            // Assuming incomingData exposes a verification mechanism or signature payload
            if (incomingData.Signature == null ||
                !P2PCrypto.TestSignature(
                    incomingData.GetNodeDataHash(),
                    incomingData.PublicVerifyKey,
                    incomingData.Signature))
            {
                _logger.LogWarning("[P2P Security] Cryptographic signature invalid for Node: {NodeId} via {Url}. Dropping payload.",
                    incomingData.NodeId, sourceUrl);
                return;
            }


            _logger.LogInformation("[P2P Bootstrap] Adding unmapped node profile discovered via seed: {NodeId}", incomingData.NodeId);

            // Maps the immutable structure straight to your today partition
            await _peerService.UpdatePeerAsync(incomingData);
        }
        else
        {
            _logger.LogDebug("[P2P Bootstrap] NodeId {NodeId} already exists in today's tracking registry. Skipping.", incomingData.NodeId);
        }
    }

}