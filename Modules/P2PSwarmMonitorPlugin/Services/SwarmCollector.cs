using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Models.Network;
using P2PModule.Services.Connection;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PSwarmMonitorPlugin.Services;

public class NodeReport
{
    public string NodeId { get; set; } = string.Empty;
    /// <summary>self, mesh, http or unreachable (for pushed reports: how the last one arrived)</summary>
    public string Via { get; set; } = "unreachable";
    public string? Error { get; set; }
    public double Millis { get; set; }
    /// <summary>Pushed reports: seconds since the collector received the last one.</summary>
    public double? AgeSeconds { get; set; }
    public NodeStatus? Status { get; set; }
}

public class SwarmSnapshot
{
    public DateTime GatheredUtc { get; set; }
    public string Monitor { get; set; } = string.Empty;
    /// <summary>collector (pushed reports), pull (asked on demand) </summary>
    public string Mode { get; set; } = "pull";
    public string? Collector { get; set; }
    public int PushIntervalSeconds { get; set; }
    public List<NodeReport> Nodes { get; set; } = new();
}

/// <summary>
/// Every node pushes its status to the collector (CollectorNodeId) every PushIntervalSeconds, over the mesh - relayed
/// where there is no direct link - and, if that fails, directly over HTTP to the collector's advertised loopback
/// endpoint (test stand). Undelivered reports wait (up to KeepPending) and go out once the collector is reachable.
/// The collector stores them (ReportStore). Without a collector, the page asks every node on demand (router command).
/// A node accepts / answers only nodes its access rules let connect.
/// </summary>
public class SwarmCollector : BackgroundService
{
    public const string AskCommand = "SwarmMonitorStatus";
    public const string PushCommand = "SwarmMonitorPush";
    public const string HttpStatusPath = "/p2p/swarm-monitor/status";
    public const string HttpPushPath = "/p2p/swarm-monitor/push";
    public const string HttpClientName = "swarm-monitor";

    private readonly NodeStatusBuilder _builder;
    private readonly ReportStore _store;
    private readonly IP2PRouterService _router;
    private readonly IPeerTracker _peers;
    private readonly IRatingService _rating;
    private readonly INodeIdentityService _identity;
    private readonly IHttpClientFactory _http;
    private readonly IOptionsMonitor<MonitorSettings> _settings;
    private readonly ILogger<SwarmCollector> _logger;
    private readonly SemaphoreSlim _gatherLock = new(1, 1);
    private readonly Queue<NodeStatus> _pending = new();
    private SwarmSnapshot? _last;
    private bool _warnedUnreachable;

    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public SwarmCollector(NodeStatusBuilder builder, ReportStore store, IP2PRouterService router, IPeerTracker peers, IRatingService rating,
        INodeIdentityService identity, IHttpClientFactory http, IOptionsMonitor<MonitorSettings> settings, ILogger<SwarmCollector> logger)
    {
        _builder = builder; _store = store; _router = router; _peers = peers; _rating = rating; _identity = identity; _http = http;
        _settings = settings; _logger = logger;
    }

    private string Collector => (_settings.CurrentValue.CollectorNodeId ?? string.Empty).Trim();
    public bool IsCollector => Collector.Length > 0 && Collector.Equals(_identity.NodeId, StringComparison.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _router.RegisterCommandHandler(AskCommand, HandleAskAsync);
        _router.RegisterCommandHandler(PushCommand, HandlePushAsync);

        try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PushTickAsync(); }
            catch (Exception ex) { _logger.LogDebug(ex, "[Swarm monitor] Push tick failed."); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(2, _settings.CurrentValue.PushIntervalSeconds)), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ---------------- push ----------------

    private async Task PushTickAsync()
    {
        string collector = Collector;
        if (collector.Length == 0) return;
        var status = _builder.Build();
        if (IsCollector) { _store.Add(status, "self"); return; }

        lock (_pending)
        {
            _pending.Enqueue(status);
            while (_pending.Count > Math.Max(1, _settings.CurrentValue.KeepPending)) _pending.Dequeue();
        }
        // Oldest first; stop at the first one that does not get through
        while (true)
        {
            NodeStatus? next;
            lock (_pending) { if (!_pending.TryPeek(out next)) break; }
            if (!await DeliverAsync(collector, next!)) break;
            lock (_pending) { if (_pending.TryPeek(out var head) && ReferenceEquals(head, next)) _pending.Dequeue(); }
        }
    }

    private async Task<bool> DeliverAsync(string collector, NodeStatus status)
    {
        string json = JsonSerializer.Serialize(status);
        bool known = _peers.GetPeer(collector)?.Identity != null;
        if (known)   // the router can only route to a node it knows
        {
            try
            {
                var res = await _router.SendRequestAsync(collector, PushCommand, json,
                    new RouteSettings { Timeout = TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.RequestTimeoutSeconds)) });
                if (res.IsSuccess && res.Payload == "OK") { _warnedUnreachable = false; return true; }
            }
            catch { }
        }

        if (_settings.CurrentValue.HttpFallback)
        {
            var endpoints = LoopbackEndpoints(collector).ToList();
            string configured = (_settings.CurrentValue.CollectorEndpoint ?? string.Empty).Trim();
            if (configured.Length > 0 && !endpoints.Contains(configured, StringComparer.OrdinalIgnoreCase)) endpoints.Add(configured);
            foreach (var ep in endpoints)
            {
                try
                {
                    var client = _http.CreateClient(HttpClientName);
                    var resp = await client.PostAsJsonAsync($"http://{ep}{HttpPushPath}", status);
                    if (resp.IsSuccessStatusCode && (await resp.Content.ReadAsStringAsync()) == "OK") { _warnedUnreachable = false; return true; }
                }
                catch { }
            }
        }
        if (!_warnedUnreachable)
        {
            _logger.LogInformation("[Swarm monitor] Collector {Collector} not reachable ({Why}); keeping reports (up to {Keep}) until it is.",
                collector, known ? "no answer over the mesh or HTTP" : "not known here yet and no CollectorEndpoint answered", _settings.CurrentValue.KeepPending);
            _warnedUnreachable = true;
        }
        return false;
    }

    private Task<string> HandlePushAsync(string senderNodeId, P2PPacketEnvelope frame, CancellationToken ct)
    {
        if (!IsCollector) return Task.FromResult("NOT_COLLECTOR");
        if (!_rating.IsConnectivityValid(senderNodeId)) return Task.FromResult("DENIED");
        try
        {
            var status = JsonSerializer.Deserialize<NodeStatus>(frame.SerializedPayload ?? string.Empty, Json);
            // A node reports for itself only
            if (status == null || !status.NodeId.Equals(senderNodeId, StringComparison.OrdinalIgnoreCase)) return Task.FromResult("REJECTED");
            _store.Add(status, "mesh");
            return Task.FromResult("OK");
        }
        catch { return Task.FromResult("REJECTED"); }
    }

    /// <summary>HTTP push (loopback callers only - checked by the endpoint).</summary>
    public bool AcceptHttpPush(NodeStatus? status)
    {
        if (!IsCollector || status == null || string.IsNullOrEmpty(status.NodeId)) return false;
        _store.Add(status, "http");
        return true;
    }

    // ---------------- on-demand ----------------

    private Task<string> HandleAskAsync(string senderNodeId, P2PPacketEnvelope frame, CancellationToken ct)
    {
        if (!_rating.IsConnectivityValid(senderNodeId)) return Task.FromResult("DENIED");
        return Task.FromResult(JsonSerializer.Serialize(_builder.Build()));
    }

    /// <summary>The page's data: on the collector, the pushed reports (unless <paramref name="ask"/>); elsewhere, asking every node.</summary>
    public async Task<SwarmSnapshot> SnapshotAsync(bool ask)
    {
        if (IsCollector && !ask)
        {
            var now = DateTime.UtcNow;
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in _peers.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
                if (!string.IsNullOrEmpty(n?.Identity?.NodeId)) known.Add(n.Identity.NodeId);
            var reports = _store.Latest().Select(r => new NodeReport
            {
                NodeId = r.NodeId, Via = r.Via, AgeSeconds = Math.Round((now - r.ReceivedUtc).TotalSeconds), Status = r.Status,
            }).ToList();
            // Nodes we know of that never reported
            foreach (var id in known.Where(id => !reports.Any(r => r.NodeId.Equals(id, StringComparison.OrdinalIgnoreCase))))
                reports.Add(new NodeReport { NodeId = id, Via = "unreachable", Error = "no report received yet" });
            return new SwarmSnapshot
            {
                GatheredUtc = now, Monitor = _identity.NodeId, Mode = "collector", Collector = Collector,
                PushIntervalSeconds = _settings.CurrentValue.PushIntervalSeconds,
                // one row per node: a node can be answered both over the mesh and over http - keep the best answer
                Nodes = reports.GroupBy(r => r.NodeId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderBy(r => r.Via switch { "self" => 0, "mesh" => 1, "http" => 2, _ => 3 }).First())
                    .OrderBy(r => r.NodeId, StringComparer.Ordinal).ToList(),
            };
        }
        var snap = await GatherAsync(fresh: ask);
        snap.Collector = Collector.Length > 0 ? Collector : null;
        return snap;
    }

    private async Task<SwarmSnapshot> GatherAsync(bool fresh)
    {
        var cached = _last;
        var maxAge = TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.CacheSeconds));
        if (!fresh && cached != null && DateTime.UtcNow - cached.GatheredUtc < maxAge) return cached;

        await _gatherLock.WaitAsync();
        try
        {
            cached = _last;
            if (!fresh && cached != null && DateTime.UtcNow - cached.GatheredUtc < maxAge) return cached;

            string self = _identity.NodeId;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in _peers.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
                if (!string.IsNullOrEmpty(n?.Identity?.NodeId) && !n.Identity.NodeId.Equals(self, StringComparison.OrdinalIgnoreCase))
                    ids.Add(n.Identity.NodeId);

            var reports = new ConcurrentBag<NodeReport> { new NodeReport { NodeId = self, Via = "self", Status = _builder.Build() } };
            await Task.WhenAll(ids.Select(async id => reports.Add(await AskAsync(id))));

            var snap = new SwarmSnapshot
            {
                GatheredUtc = DateTime.UtcNow, Monitor = self, Mode = "pull",
                // one row per node: a node can be answered both over the mesh and over http - keep the best answer
                Nodes = reports.GroupBy(r => r.NodeId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderBy(r => r.Via switch { "self" => 0, "mesh" => 1, "http" => 2, _ => 3 }).First())
                    .OrderBy(r => r.NodeId, StringComparer.Ordinal).ToList(),
            };
            _last = snap;
            return snap;
        }
        finally { _gatherLock.Release(); }
    }

    private async Task<NodeReport> AskAsync(string nodeId)
    {
        var report = new NodeReport { NodeId = nodeId };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var res = await _router.SendRequestAsync(nodeId, AskCommand, "{}",
                new RouteSettings { Timeout = TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.RequestTimeoutSeconds)) });
            if (res.IsSuccess && !string.IsNullOrEmpty(res.Payload) && res.Payload != "DENIED")
            {
                report.Status = JsonSerializer.Deserialize<NodeStatus>(res.Payload, Json);
                if (report.Status != null) { report.Via = "mesh"; report.Millis = sw.Elapsed.TotalMilliseconds; return report; }
            }
            report.Error = res.Payload == "DENIED" ? "refused over the mesh" : res.Error ?? "no answer over the mesh";
        }
        catch (Exception ex) { report.Error = ex.Message; }

        if (_settings.CurrentValue.HttpFallback)
        {
            foreach (var ep in LoopbackEndpoints(nodeId))
            {
                try
                {
                    var status = await _http.CreateClient(HttpClientName).GetFromJsonAsync<NodeStatus>($"http://{ep}{HttpStatusPath}", Json);
                    if (status != null) { report.Status = status; report.Via = "http"; report.Millis = sw.Elapsed.TotalMilliseconds; return report; }
                }
                catch (Exception ex) { report.Error += "; http: " + ex.Message; }
            }
        }
        report.Millis = sw.Elapsed.TotalMilliseconds;
        return report;
    }

    private IEnumerable<string> LoopbackEndpoints(string nodeId)
    {
        foreach (var ep in _peers.GetPeer(nodeId)?.Identity?.SignalingEndpoints ?? new List<string>())
        {
            string host = ep.Split(':')[0];
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]") yield return ep;
        }
    }
}
