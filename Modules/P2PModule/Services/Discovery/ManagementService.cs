// [full-implementation]
using P2PModule.Services.Rating;
using System.Text.Json;

using Common.Code;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Interfaces;
using P2PModule.Models;
using P2PModule.Models.Network;
using P2PModule.Services.Connection;
using P2PModule.Services.Maintenance;
using P2PModule.Services.Persistence;
using ProcessorApplication.Utils;

namespace P2PModule.Services.Discovery;


/// <summary>
/// Orchestrates mesh constraints, slot deficit allocations, keep-alive pings, and 
/// progressive sharded consensus updates using the ConsensusMergeEngine abstraction.
/// </summary>
public class ManagementService : BackgroundService, IMeshManagementService, IDisposable
{
    public const string OutboundConnectionType = "outbound";

    private readonly ILogger<ManagementService> _logger;
    private readonly IOptionsMonitor<P2PSettings> _settings;
    private readonly HttpClient _http;
    private readonly IP2PRouterService _p2pRouter;
    private readonly IPeerConnectionManager _connectionManager;
    private readonly INodeIdentityService _identity;
    private readonly IPeerTracker _peerTracker;
    private readonly IConsensusStore _consensusStore;
    private readonly IConsensusMergeEngine _mergeEngine;
    private readonly IConsensusSessionManager _sessions;
    private readonly IGenericChannelSyncService _channelSync;
    private readonly IRatingService _ratingService;
    private readonly P2PModule.Services.Maintenance.IEvilBehaviour? _evil;   // swarm test only (cartel surrounds targets)

    // Extra-link trimming: links opened for a consensus session, a delta or a pull are dialled as "outbound" too,
    // and gossip keeps them from ever going idle, so after a session every node stayed linked to most of the swarm.
    // They are closed once the node has been out of a session for ExtraLinkQuietPeriod.
    private static readonly TimeSpan ExtraLinkQuietPeriod = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ExtraLinkMinAge = TimeSpan.FromMinutes(2);
    private DateTime _lastBusyUtc = DateTime.UtcNow;

    private Timer? _heartbeatTimer;
    private IDisposable? _settingsChangeListener;

    // Wake-up consensus bookkeeping (DiscoverNewConsensus). Each connection is asked at most once per day:
    // key = node id + when that connection was opened, so a peer that reconnects counts as new.
    // With nobody new to ask, DiscoverNewConsensus does nothing (no staging files) until a new peer connects.
    private readonly object _wakeUpLock = new();
    private string _wakeUpDay = string.Empty;
    private readonly HashSet<string> _wakeUpTriedConnections = new(StringComparer.OrdinalIgnoreCase);
    private bool _wakeUpWaitingLogged;

    public ManagementService(
       ILogger<ManagementService> logger,
       IOptionsMonitor<P2PSettings> settings,
       HttpClient http,
       IP2PRouterService p2pRouter,
       IPeerConnectionManager connectionManager,
       INodeIdentityService identity,
       IPeerTracker peerTracker,
       IConsensusStore consensusStore,
       IConsensusMergeEngine mergeEngine,
       IConsensusSessionManager sessions,
       IGenericChannelSyncService channelSync,
       IRatingService ratingService,
       P2PModule.Services.Maintenance.IEvilBehaviour? evil = null)
    {
        _evil = evil;
        _ratingService = ratingService;
        _sessions = sessions;
        _channelSync = channelSync;
        _identity = identity;
        _peerTracker = peerTracker;
        _consensusStore = consensusStore;
        _connectionManager = connectionManager;
        _p2pRouter = p2pRouter;
        _http = http;
        _logger = logger;
        _settings = settings;
        _mergeEngine = mergeEngine;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // BINDING: Register default command handlers inside Router's registry
        _p2pRouter.RegisterCommandHandler("Ping", async (senderId, envelope, token) =>
        {
            return "{\"Status\":\"PONG\"}";
        });

        _p2pRouter.RegisterCommandHandler("RequestConsensusWakeUpSegmented", RequestConsensusWakeUpSegmented_Handler);


        double periodMs = _settings.CurrentValue?.KeepAlivePeriodMs > 0 ? _settings.CurrentValue.KeepAlivePeriodMs : 30000;
        _heartbeatTimer = new Timer(
            _ => _ = PerformKeepAliveHeartbeatsAsync(),
            null,
            TimeSpan.FromMilliseconds(periodMs),
            TimeSpan.FromMilliseconds(periodMs));

        // Kept in _settingsChangeListener so Dispose actually unsubscribes (it was discarded before).
        _settingsChangeListener = _settings.OnChangeDebounced(UpdateSettings);

        return Task.CompletedTask;
    }

    private async Task PerformKeepAliveHeartbeatsAsync()
    {
        try
        {
            var activeConnections = _connectionManager.GetActiveConnections().ToList();
            foreach (var conn in activeConnections)
            {
                if (conn != null && !string.IsNullOrEmpty(conn.NodeId))
                {
                    await SendHeartbeatAsync(conn.NodeId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[P2P Management] Exception in keep-alive heartbeat execution loop.");
        }
    }

    private void UpdateSettings(P2PSettings settings)
    {
        double periodMs = _settings.CurrentValue?.KeepAlivePeriodMs > 0 ? _settings.CurrentValue.KeepAlivePeriodMs : 3000;

        _heartbeatTimer?.Change(TimeSpan.FromMilliseconds(periodMs), TimeSpan.FromMilliseconds(periodMs));
    }

    public async Task PerformInitialHandshakeAsync()
    {
        var allCandidates = _peerTracker.GetAvailableNodes(PeerTracker.DefaultNodeComparer).ToList();

        if (!allCandidates.Any()) return;

        var trackers = allCandidates.Where(n => n.Identity.Roles.Contains("tracker")).ToList();

        int connections = 0;
        // 1. Prioritize connecting to a bootstrap Tracker authority node
        foreach (var tracker in trackers)
        {
            var connected = await _connectionManager.ConnectPeerAsync(
                tracker.Identity.NodeId,
                tracker.Identity.SignalingEndpoints.ToArray(),
                OutboundConnectionType);

            if (connected != null)
            {
                ++connections;
                break;
            }
            allCandidates.Remove(tracker);
        }

        // 2. Fulfill outbound slots selecting unconnected diverse candidate profiles
        int connectionsNeeded = _settings.CurrentValue.TargetOutboundConnections;
        foreach (var node in allCandidates)
        {
            var connected = await _connectionManager.ConnectPeerAsync(
                node.Identity.NodeId,
                node.Identity.SignalingEndpoints.ToArray(),
                OutboundConnectionType);
            if (connected != null)
            {
                ++connections;
            }
            if (connections >= connectionsNeeded) break;
        }
    }

    public async Task MaintainOutboundConnectionsAsync()
    {
        _logger.LogInformation("[P2P Mesh Management] Commencing partial-mesh topology check.");

        var activeConnections = _connectionManager.GetActiveConnections().ToList();

        var inboundConnections = activeConnections
            .Where(c => c.ConnectionTypes.Contains("inbound") &&
                        c.PeerConnection != null &&
                        c.PeerConnection.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected)
            .ToList();

        var currentOutbounds = _connectionManager.GetActiveConnections()
            .Where(c => c.ConnectionTypes.Contains(OutboundConnectionType) &&
                        c.PeerConnection != null &&
                        c.PeerConnection.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected)
            .ToList();

        // Repair tracker links if missing
        bool hasTrackerOutbound = currentOutbounds.Any(o =>
            _peerTracker.GetPeer(o.NodeId)?.Identity.Roles.Contains("tracker") == true);

        if (!hasTrackerOutbound)
        {
            var trackers = _peerTracker.GetAvailableNodes(PeerTracker.DefaultNodeComparer)
                .Where(n => n.Identity.Roles.Contains("tracker") && n.Identity.NodeId != _identity.NodeId)
                .ToList();

            foreach (var tracker in trackers)
            {
                if (currentOutbounds.Any(o => o.NodeId == tracker.Identity.NodeId)) continue;

                var connected = await _connectionManager.ConnectPeerAsync(
                    tracker.Identity.NodeId,
                    tracker.Identity.SignalingEndpoints.ToArray(),
                    OutboundConnectionType);
                if (connected != null) break;
            }
        }

        // Fulfill remaining target outbound slots
        currentOutbounds = _connectionManager.GetActiveConnections()
            .Where(c => c.ConnectionTypes.Contains(OutboundConnectionType) &&
                        c.PeerConnection != null &&
                        c.PeerConnection.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected)
            .ToList();

        // Swarm test (cartel): dial the targets this node surrounds, whatever the slot count
        foreach (var t in _evil?.TargetsToHold() ?? Array.Empty<string>())
        {
            if (currentOutbounds.Any(o => o.NodeId.Equals(t, StringComparison.OrdinalIgnoreCase)) ||
                inboundConnections.Any(i => i.NodeId.Equals(t, StringComparison.OrdinalIgnoreCase))) continue;
            var peer = _peerTracker.GetPeer(t);
            if (peer?.Identity?.SignalingEndpoints == null) continue;
            await _connectionManager.ConnectPeerAsync(t, peer.Identity.SignalingEndpoints.ToArray(), OutboundConnectionType);
        }

        // One outbound slot goes to a random allowed node, not by preference: a few well-rated nodes (a cartel) cannot
        // take all of a node's links, and we keep observing nodes outside our own group
        if (_settings.CurrentValue.RandomOutboundSlot) await KeepRandomSlotAsync(currentOutbounds, inboundConnections);

        int targetConnections = _settings.CurrentValue.TargetOutboundConnections;
        if (currentOutbounds.Count < targetConnections)
        {
            int connectionsNeeded = targetConnections - currentOutbounds.Count;
            var candidates = _peerTracker.GetLastSeenNodes(PeerTracker.DefaultNodeComparer).ToList();
            if (candidates.Count == 0)
            {
                candidates = _peerTracker.GetAvailableNodes(PeerTracker.DefaultNodeComparer).ToList();
            }

            string myNodeId = _identity.NodeId;
            var activeInboundIds = inboundConnections.Select(i => i.NodeId).ToHashSet();
            var activeOutboundIds = currentOutbounds.Select(o => o.NodeId).ToHashSet();

            var preferredCandidates = candidates.Where(c =>
                c.Identity.NodeId != myNodeId &&
                !activeOutboundIds.Contains(c.Identity.NodeId) &&
                !activeInboundIds.Contains(c.Identity.NodeId)).ToList();

            var fallbackCandidates = candidates.Where(c =>
                c.Identity.NodeId != myNodeId &&
                !activeOutboundIds.Contains(c.Identity.NodeId) &&
                activeInboundIds.Contains(c.Identity.NodeId)).ToList();

            // Our group first (rating x opinion agreement); others are still dialled when ours run out
            var prioritizedPool = preferredCandidates.OrderByDescending(c => _ratingService.GetPreference(c.Identity.NodeId))
                .Concat(fallbackCandidates.OrderByDescending(c => _ratingService.GetPreference(c.Identity.NodeId))).ToList();

            foreach (var candidate in prioritizedPool)
            {
                var connected = await _connectionManager.ConnectPeerAsync(
                    candidate.Identity.NodeId,
                    candidate.Identity.SignalingEndpoints.ToArray(),
                    OutboundConnectionType);
                if (connected != null)
                {
                    --connectionsNeeded;
                    if (connectionsNeeded <= 0) break;
                }
            }
        }
    }

    /// <summary>Closes the outbound links that are not mesh slots (GetCaredForNodeIds): the ones dialled for a consensus
    /// session, a delta or a pull. Only links this node dialled and the other side did not (no "inbound" mark) are closed,
    /// so another node's slot is never cut; relayed / temporary links, fresh links and anything while a session or a
    /// channel walk runs are left alone.</summary>
    public async Task<int> TrimExtraLinksAsync()
    {
        await EnsureBridgeAsync();   // every 30 s, sessions or not: a site must not stay cut off
        var now = DateTime.UtcNow;
        if (_sessions.IsBusy() || _channelSync.GetActiveWalkChannelIds().Count > 0) { _lastBusyUtc = now; return 0; }
        if (now - _lastBusyUtc < ExtraLinkQuietPeriod) return 0;

        var cared = GetCaredForNodeIds();
        var hold = new HashSet<string>(_evil?.TargetsToHold() ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        // Bridge: keep one link to a publicly reachable node (one advertising a public address). The slots are the
        // oldest links, and links inside one's own network always come up first - without this a site's nodes trimmed
        // every link to the outside world and the mesh split into islands.
        if (!cared.Any(IsPubliclyReachable))
        {
            var bridge = _connectionManager.GetActiveConnections()
                .Where(c => c?.NodeId != null && c.ConnectionTypes.Contains(OutboundConnectionType) && IsPubliclyReachable(c.NodeId))
                .OrderBy(c => c.ConnectedAt).Select(c => c.NodeId).FirstOrDefault();
            if (bridge != null) hold.Add(bridge);
        }
        var extra = _connectionManager.GetActiveConnections()
            .Where(c => c?.NodeId != null && !hold.Contains(c.NodeId) &&
                        c.ConnectionTypes.Contains(OutboundConnectionType) &&
                        c.ConnectionTypes.All(t => t == OutboundConnectionType) &&   // not inbound / temporary / relay
                        !cared.Contains(c.NodeId) &&
                        now - c.ConnectedAt >= ExtraLinkMinAge)
            .Select(c => c.NodeId)
            .ToList();
        if (extra.Count == 0) return 0;

        foreach (var nodeId in extra)
            await _connectionManager.KillConnectionAsync(nodeId, "extra link closed: not a mesh slot (TargetOutboundConnections) and no session running");
        _logger.LogInformation("[P2P Mesh Management] Closed {Count} extra link(s) after the session: {Nodes}. Kept mesh slots: {Kept}.",
            extra.Count, string.Join(", ", extra), string.Join(", ", cared));
        return extra.Count;
    }

    public async Task<bool> DiscoverNewConsensus()
    {
        string syncDate = P2PTime.UtcNow.ToString("yyyy-MM-dd");

        // A running consensus session collects today's records itself; a wake-up sync next to it only duplicates the
        // traffic and commits a single-source copy in the middle of the session.
        if (_sessions.IsBusy()) return false;

        var activeConnections = _connectionManager.GetActiveConnections().ToList();

        // Only connections we haven't asked yet today. Settles when there is nobody new: no staging, no files.
        List<ActivePeerConnection> targets;
        lock (_wakeUpLock)
        {
            if (!string.Equals(_wakeUpDay, syncDate, StringComparison.Ordinal))
            {
                _wakeUpDay = syncDate;
                _wakeUpTriedConnections.Clear();
                _wakeUpWaitingLogged = false;
            }

            // Only links whose control channel is open: one still opening would fail as OFFLINE and roll the staging
            // back; it is not marked as asked, so the next check takes it once its channel is up
            var untried = activeConnections.Where(c => !_wakeUpTriedConnections.Contains(WakeUpKey(c)) &&
                c.DataChannels.TryGetValue(PeerConnectionManager.ControlChannel, out var control) &&
                control.readyState == SIPSorcery.Net.RTCDataChannelState.open).ToList();

            // Trackers first; other peers (best trust first) once no untried tracker is left
            var untriedTrackers = untried.Where(c =>
                _peerTracker.GetPeer(c.NodeId)?.Identity.Roles.Contains("tracker") == true).ToList();

            targets = untriedTrackers.Any() ? untriedTrackers :
                untried.OrderByDescending(c => _ratingService.GetPreference(c.NodeId)).ToList();

            if (targets.Count == 0)
            {
                if (!_wakeUpWaitingLogged)
                {
                    _wakeUpWaitingLogged = true;
                    _logger.LogInformation(
                        "[P2P Mesh Management] No new peer to take today's consensus from ({Count} connection(s) already asked). Waiting until a new peer connects.",
                        activeConnections.Count);
                }
                return false;
            }

            _wakeUpWaitingLogged = false;
        }

        _logger.LogInformation("[P2P Mesh Management] Launching progressive chunk-based consensus sync from {Count} new peer(s)...", targets.Count);

        // Initialize disk staging via ConsensusMergeEngine (only now that there is someone to sync with)
        ConsensusMergeOperation stagingOp = await _mergeEngine.CreateStagingOperationAsync(syncDate, "wakeup");

        bool synced = false;

        foreach (var target in targets)
        {
            lock (_wakeUpLock)
            {
                _wakeUpTriedConnections.Add(WakeUpKey(target));
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int receivedNodes = 0;

            int configuredTimeout = _settings.CurrentValue.DefaultRequestTimeoutSeconds > 0 ? _settings.CurrentValue.DefaultRequestTimeoutSeconds : 10;
            var interChunkTimeout = TimeSpan.FromSeconds(configuredTimeout / 2 > 0 ? configuredTimeout / 2 : 5);

            using var cts = new CancellationTokenSource();

            try
            {
                await _p2pRouter.SendRequestProgressiveAsync(
                    target.NodeId,
                    "RequestConsensusWakeUpSegmented",
                    JsonSerializer.Serialize(new { BatchSize = 40 }),
                    async (chunkJson, error, progress, finished) =>
                    {
                        if (!string.IsNullOrEmpty(error))
                        {
                            tcs.TrySetException(new Exception(error));
                            return;
                        }

                        if (!string.IsNullOrEmpty(chunkJson))
                        {
                            var docSegment = JsonSerializer.Deserialize<NodesTransferContainer>(chunkJson);
                            if (docSegment != null && docSegment.Nodes != null && docSegment.Nodes.Count > 0)
                            {
                                await _mergeEngine.StageIncomingNodeSetAsync(stagingOp, target.NodeId, docSegment.Nodes);
                                Interlocked.Add(ref receivedNodes, docSegment.Nodes.Count);
                            }
                        }

                        if (finished) tcs.TrySetResult(true);
                    },
                    new RouteSettings
                    {
                        Timeout = interChunkTimeout,
                        CancellationToken = cts.Token
                    });

                await tcs.Task;
                cts.Cancel();

                if (Volatile.Read(ref receivedNodes) == 0)
                {
                    _logger.LogInformation("[P2P Mesh Management] Peer {Id} had no consensus nodes to share. Trying the next one.", target.NodeId);
                    await _mergeEngine.ResetIterationMergeAsync(stagingOp);
                    continue;
                }

                await _mergeEngine.FinalizeIterationAsync(stagingOp);
                synced = true;
                break; // Synced successfully from this peer
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[P2P Mesh Management] Progressive sync failed targeting node {Id}: {Msg}. Iterating to fallback.", target.NodeId, ex.Message);
                cts.Cancel();
                // Drop only this peer's partial data; the workspace stays usable for the next peer.
                await _mergeEngine.ResetIterationMergeAsync(stagingOp);
            }
        }

        if (synced)
        {
            await _mergeEngine.FinalizeTotalMergeAsync(stagingOp);
            return true;
        }

        await _mergeEngine.AbortMergeOperationAsync(stagingOp);
        return false;
    }

    private static string WakeUpKey(ActivePeerConnection connection) =>
        $"{connection.NodeId}@{connection.ConnectedAt.Ticks}";

    private async Task<string> RequestConsensusWakeUpSegmented_Handler(string senderNodeId, P2PPacketEnvelope envelope, CancellationToken cancelToken)
    {
        _logger.LogInformation("[Consensus Coordinator] Serving latest finalized consensus segments to peer: {Id}", senderNodeId);

        var latestDayKey = _consensusStore.GetAvailableHistoricalDays()
            .OrderByDescending(d => d)
            .FirstOrDefault();

        if (string.IsNullOrEmpty(latestDayKey))
        {
            await _p2pRouter.SendProgressiveResponseAsync(senderNodeId, envelope.MessageId, envelope.CommandType, "{}", 100, true, "NO_DATA");
            return string.Empty;
        }

        var nodeIds = _consensusStore.GetHistoricalPeers(latestDayKey);
        if (nodeIds == null || nodeIds.Count == 0)
        {
            await _p2pRouter.SendProgressiveResponseAsync(senderNodeId, envelope.MessageId, envelope.CommandType, "{}", 100, true, "NO_DATA");
            return string.Empty;
        }

        int totalNodesCount = nodeIds.Count;
        int batchSize = 40;
        int totalChunks = (int)Math.Ceiling((double)totalNodesCount / batchSize);

        for (int i = 0; i < totalChunks; i++)
        {
            var chunkIds = nodeIds.Skip(i * batchSize).Take(batchSize).ToList();
            var nodesInChunk = new List<PeerNodeTransferred>();

            foreach (var id in chunkIds)
            {
                var peerHistoric = _consensusStore.GetHistoricalPeer(latestDayKey, id);
                if (peerHistoric != null)
                {
                    nodesInChunk.Add(new PeerNodeTransferred
                    {
                        Identity = peerHistoric.Identity,
                        TrustScore = peerHistoric.TrustScore,
                        LastSeen = peerHistoric.LastSeen
                    });
                }
            }

            var docSegment = new NodesTransferContainer
            {
                Nodes = nodesInChunk
            };

            string chunkSerialized = JsonSerializer.Serialize(docSegment);
            double progressPercent = (double)(i + 1) / totalChunks * 100.0;
            bool isCompleted = (i == totalChunks - 1);

            await _p2pRouter.SendProgressiveResponseAsync(
                senderNodeId,
                envelope.MessageId,
                envelope.CommandType,
                chunkSerialized,
                progressPercent,
                isCompleted);

            await Task.Delay(30, cancelToken);
        }

        return string.Empty;
    }

    private DateTime _lastBridgeAttemptUtc = DateTime.MinValue;

    /// <summary>
    /// A node with no link to any publicly reachable node, but knowing one, dials one (a bridge out of its own network).
    /// The outbound slots fill up with the nodes nearest by - inside one's own network they always answer first - so
    /// without this a site never dialled out again once its first outside links were gone. Kept by the trim (Bridge).
    /// </summary>
    private async Task EnsureBridgeAsync()
    {
        if (DateTime.UtcNow - _lastBridgeAttemptUtc < TimeSpan.FromSeconds(60)) return;
        if (IsPubliclyReachable(_identity.NodeId)) { BridgeNote("we are publicly reachable ourselves"); return; }
        var active = _connectionManager.GetActiveConnections()
            .Where(c => c?.NodeId != null && c.PeerConnection?.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected).ToList();
        var have = active.FirstOrDefault(c => IsPubliclyReachable(c.NodeId));
        if (have != null)
        {
            BridgeNote($"linked to {have.NodeId} (types {string.Join("+", have.ConnectionTypes)}, last activity {(int)(DateTime.UtcNow - have.LastActivity).TotalSeconds} s ago)");
            return;
        }
        var known = _peerTracker.GetAvailableNodes(PeerTracker.DefaultNodeComparer)
            .Where(n => n.Identity?.NodeId != null && n.Identity.NodeId != _identity.NodeId && IsPubliclyReachable(n.Identity.NodeId)).ToList();
        var candidates = known
            .Where(n => n.Identity.SignalingEndpoints?.Count > 0 && _ratingService.IsConnectivityValid(n.Identity.NodeId))
            .OrderByDescending(n => _ratingService.GetPreference(n.Identity.NodeId)).Take(3).ToList();
        if (candidates.Count == 0) { BridgeNote($"no bridge: {known.Count} publicly reachable node(s) known, none allowed to connect"); return; }
        _lastBridgeAttemptUtc = DateTime.UtcNow;
        foreach (var c in candidates)
        {
            var conn = await _connectionManager.ConnectPeerAsync(c.Identity.NodeId, c.Identity.SignalingEndpoints.ToArray(), OutboundConnectionType);
            if (conn == null) continue;
            _logger.LogInformation("[P2P Mesh Management] Bridge out of the local network: linked to publicly reachable {NodeId}.", c.Identity.NodeId);
            return;
        }
        _logger.LogInformation("[P2P Mesh Management] No publicly reachable node answered ({Count} tried); retrying in a minute.", candidates.Count);
    }

    private string? _lastBridgeNote;
    private DateTime _lastBridgeNoteUtc = DateTime.MinValue;
    /// <summary>Logs the bridge check's state when it changes, or every 5 minutes (diagnosis of split meshes).</summary>
    private void BridgeNote(string note)
    {
        if (note == _lastBridgeNote && DateTime.UtcNow - _lastBridgeNoteUtc < TimeSpan.FromMinutes(5)) return;
        _lastBridgeNote = note; _lastBridgeNoteUtc = DateTime.UtcNow;
        _logger.LogInformation("[P2P Mesh Management] Bridge check: {Note}.", note);
    }

    /// <summary>Whether a node advertises a signalling endpoint outside localhost and private address ranges.</summary>
    private bool IsPubliclyReachable(string nodeId)
    {
        var eps = _peerTracker.GetPeer(nodeId)?.Identity?.SignalingEndpoints;
        if (eps == null) return false;
        foreach (var ep in eps)
        {
            string host = ep;
            int s = host.IndexOf("://", StringComparison.Ordinal); if (s >= 0) host = host[(s + 3)..];
            host = host.Split('/')[0];
            if (host.StartsWith("[")) host = host.Trim('[').Split(']')[0];
            else if (host.Count(ch => ch == ':') == 1) host = host.Split(':')[0];
            if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) continue;
            if (System.Net.IPAddress.TryParse(host, out var ip))
            {
                if (System.Net.IPAddress.IsLoopback(ip)) continue;
                var b = ip.GetAddressBytes();
                bool priv = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    ? b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || (b[0] == 169 && b[1] == 254)
                    : ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xfe) == 0xfc;
                if (priv) continue;
            }
            return true;   // a DNS name or a public address
        }
        return false;
    }

    private string? _randomSlotNodeId;

    private async Task KeepRandomSlotAsync(List<ActivePeerConnection> currentOutbounds, List<ActivePeerConnection> inbound)
    {
        if (_randomSlotNodeId != null && currentOutbounds.Any(o => o.NodeId.Equals(_randomSlotNodeId, StringComparison.OrdinalIgnoreCase))) return;
        var connected = new HashSet<string>(currentOutbounds.Select(o => o.NodeId).Concat(inbound.Select(i => i.NodeId)), StringComparer.OrdinalIgnoreCase);
        var pool = _peerTracker.GetAvailableNodes(PeerTracker.DefaultNodeComparer)
            .Where(n => n.Identity?.NodeId != null && n.Identity.NodeId != _identity.NodeId && !connected.Contains(n.Identity.NodeId) &&
                        n.Identity.SignalingEndpoints?.Count > 0 && _ratingService.IsConnectivityValid(n.Identity.NodeId))
            .OrderBy(_ => Random.Shared.Next()).Take(3).ToList();
        foreach (var c in pool)
        {
            var conn = await _connectionManager.ConnectPeerAsync(c.Identity.NodeId, c.Identity.SignalingEndpoints.ToArray(), OutboundConnectionType);
            if (conn == null) continue;
            _randomSlotNodeId = c.Identity.NodeId;
            _logger.LogInformation("[P2P Mesh Management] Random outbound slot: {NodeId}.", c.Identity.NodeId);
            return;
        }
    }

    public HashSet<string> GetCaredForNodeIds()
    {
        var outbound = _connectionManager.GetActiveConnections()
            .Where(c => c?.NodeId != null && c.ConnectionTypes.Contains(OutboundConnectionType) &&
                        c.PeerConnection?.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected)
            .OrderBy(c => c.ConnectedAt)
            .ToList();
        int slots = Math.Max(1, _settings.CurrentValue.TargetOutboundConnections);
        var cared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // the random slot is kept on top of the preference slots
        if (_randomSlotNodeId != null && outbound.Any(c => c.NodeId.Equals(_randomSlotNodeId, StringComparison.OrdinalIgnoreCase)))
        {
            cared.Add(_randomSlotNodeId);
            slots++;
        }
        var tracker = outbound.FirstOrDefault(c => _peerTracker.GetPeer(c.NodeId)?.Identity.Roles.Contains("tracker") == true);
        if (tracker != null) cared.Add(tracker.NodeId);
        foreach (var c in outbound)
        {
            if (cared.Count >= slots + (tracker != null ? 1 : 0)) break;
            cared.Add(c.NodeId);
        }
        // the bridge out of the local network is a slot too: heartbeats keep it alive (without them the idle watchdog
        // closed it a few minutes after it was made) and the trim keeps it
        if (!cared.Any(IsPubliclyReachable))
        {
            var bridge = outbound.Where(c => IsPubliclyReachable(c.NodeId)).OrderBy(c => c.ConnectedAt).FirstOrDefault();
            if (bridge != null) cared.Add(bridge.NodeId);
        }
        return cared;
    }

    public async Task PingNodesAsync()
    {
        // Keep-alive only for the links we care for (mesh slots), and only when they have been quiet: a link that
        // carried data in the last 15 s needs no keep-alive, and on a busy swarm these pings only queued behind
        // consensus data. The other links (opened for a merge, a delta, a pull) are left to go idle; the inactivity
        // watchdog closes them unless the other side keeps them.
        foreach (var nodeId in GetCaredForNodeIds())
        {
            if (_connectionManager.HeardFromRecently(nodeId, TimeSpan.FromSeconds(15))) continue;
            await _p2pRouter.SendMessage(nodeId, "Ping", "{}", new RouteSettings { Timeout = TimeSpan.FromSeconds(4) });
        }
    }

    // Per peer: which connection we last reported as up (by its start time) and when we last logged its rtt
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime ConnectedAt, DateTime LoggedUtc)> _linkLog = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> SendHeartbeatAsync(string nodeId, int timeoutSeconds = 5)
    {
        var activeConn = _connectionManager.GetConnection(nodeId);
        if (activeConn != null && activeConn.PeerConnection != null)
        {
            if (activeConn.PeerConnection.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected)
            {
                // A fresh link whose control channel is still opening has nothing to answer a ping on yet:
                // skip this beat instead of logging a failed ping (the next one finds the channel open)
                if (DateTime.UtcNow - activeConn.ConnectedAt < TimeSpan.FromSeconds(15) &&
                    (!activeConn.DataChannels.TryGetValue(PeerConnectionManager.ControlChannel, out var openingChannel) ||
                     openingChannel.readyState != SIPSorcery.Net.RTCDataChannelState.open))
                {
                    return true;
                }

                var started = DateTime.UtcNow;
                var result = await _p2pRouter.SendRequestAsync(nodeId, "Ping", "{}", new RouteSettings { Timeout = TimeSpan.FromSeconds(timeoutSeconds) });
                if (result.IsSuccess)
                {
                    await _peerTracker.UpdatePeerActivityAsync(nodeId);
                    int rtt = (int)(DateTime.UtcNow - started).TotalMilliseconds;
                    var now = DateTime.UtcNow;
                    bool isNew = !_linkLog.TryGetValue(nodeId, out var logged) || logged.ConnectedAt != activeConn.ConnectedAt;
                    if (isNew || now - logged.LoggedUtc > TimeSpan.FromSeconds(15))
                    {
                        _linkLog[nodeId] = (activeConn.ConnectedAt, now);
                        // New link: which ICE pair it uses (host / srflx = through NAT / relay = TURN), for the NAT test
                        string? ice = isNew ? P2PModule.Services.Connection.IceInfo.Describe(activeConn.PeerConnection) : null;
                        if (ice != null) _logger.LogInformation("[P2P Mesh Management] Link to {NodeId} uses ICE pair {Ice}.", nodeId, ice);
                        P2PModule.Services.Maintenance.ConsensusEventLog.WriteConnection(_settings.CurrentValue.DataStoragePath, _identity.NodeId, isNew ? "up" : "rtt", nodeId, rtt,
                            reason: ice == null ? null : "ice=" + ice);
                    }
                    return true;
                }

                // Enough context to tell a dead link from a busy node: channel state, how old this connection is,
                // and whether the thread pool is backed up (late answers then show up as "late response" in the router log).
                activeConn.DataChannels.TryGetValue("p2p-control-channel", out var controlChannel);
                _logger.LogInformation(
                    "[P2P Heartbeat] Ping to {NodeId} failed after {Ms} ms: {Error} (pc={PcState}, control channel={DcState}, connection age={AgeS}s, threadpool queue={Queue}, threads={Threads})",
                    nodeId, (int)(DateTime.UtcNow - started).TotalMilliseconds, result.Error,
                    activeConn.PeerConnection.connectionState, controlChannel?.readyState.ToString() ?? "none",
                    (int)(DateTime.UtcNow - activeConn.ConnectedAt).TotalSeconds,
                    ThreadPool.PendingWorkItemCount, ThreadPool.ThreadCount);
            }
        }

        return false;
    }

    public async Task<bool> CheckEndpointsALiveAsync(string nodeId)
    {
        var targetPeer = _peerTracker.GetPeer(nodeId);
        if (targetPeer == null) return false;

        List<string> activeEndpoints = new();
        foreach (var endpoint in targetPeer.Identity.SignalingEndpoints)
        {
            if (await IsEndpointActiveAsync(endpoint))
            {
                activeEndpoints.Add(endpoint);
            }
        }

        var target = activeEndpoints.FirstOrDefault();
        if (!string.IsNullOrEmpty(target))
        {
            await _peerTracker.UpdatePeerActivityAsync(nodeId);
            return true;
        }

        return false;
    }

    private async Task<bool> IsEndpointActiveAsync(string endpoint)
    {
        try
        {
            string pingUrl = $"{endpoint.TrimEnd('/')}/p2p/ping";
            var response = await _http.GetAsync(pingUrl);
            return response != null && response.IsSuccessStatusCode && await response.Content.ReadAsStringAsync() == "PONG";
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[P2P Transport] Ping check failed for {Endpoint}: {Msg}", endpoint, ex.Message);
            return false;
        }
    }

    public override void Dispose()
    {
        _heartbeatTimer?.Dispose();
        _settingsChangeListener?.Dispose();

        _p2pRouter.UnregisterCommandHandler("Ping");
        _p2pRouter.UnregisterCommandHandler("RequestConsensusWakeUpSegmented");


        base.Dispose();
    }
}