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
    /// <summary>self, mesh, http or unreachable</summary>
    public string Via { get; set; } = "unreachable";
    public string? Error { get; set; }
    public double Millis { get; set; }
    public NodeStatus? Status { get; set; }
}

public class SwarmSnapshot
{
    public DateTime GatheredUtc { get; set; }
    public string Monitor { get; set; } = string.Empty;
    public List<NodeReport> Nodes { get; set; } = new();
}

/// <summary>
/// Answers status requests from other nodes (router command), and gathers every known node's status for the page:
/// over the mesh first, then (if enabled) directly over HTTP at a loopback endpoint the node advertises.
/// </summary>
public class SwarmCollector : BackgroundService
{
    public const string Command = "SwarmMonitorStatus";
    public const string HttpStatusPath = "/p2p/swarm-monitor/status";
    public const string HttpClientName = "swarm-monitor";

    private readonly NodeStatusBuilder _builder;
    private readonly IP2PRouterService _router;
    private readonly IPeerTracker _peers;
    private readonly IRatingService _rating;
    private readonly INodeIdentityService _identity;
    private readonly IHttpClientFactory _http;
    private readonly IOptionsMonitor<MonitorSettings> _settings;
    private readonly ILogger<SwarmCollector> _logger;
    private readonly SemaphoreSlim _gatherLock = new(1, 1);
    private SwarmSnapshot? _last;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public SwarmCollector(NodeStatusBuilder builder, IP2PRouterService router, IPeerTracker peers, IRatingService rating,
        INodeIdentityService identity, IHttpClientFactory http, IOptionsMonitor<MonitorSettings> settings, ILogger<SwarmCollector> logger)
    {
        _builder = builder; _router = router; _peers = peers; _rating = rating; _identity = identity; _http = http; _settings = settings; _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _router.RegisterCommandHandler(Command, HandleRequestAsync);
        return Task.CompletedTask;
    }

    private Task<string> HandleRequestAsync(string senderNodeId, P2PPacketEnvelope frame, CancellationToken ct)
    {
        // Only nodes the access rules let connect may read our ratings and warnings
        if (!_rating.IsConnectivityValid(senderNodeId)) return Task.FromResult("DENIED");
        return Task.FromResult(JsonSerializer.Serialize(_builder.Build()));
    }

    public async Task<SwarmSnapshot> GatherAsync(bool fresh = false)
    {
        var cached = _last;
        if (!fresh && cached != null && DateTime.UtcNow - cached.GatheredUtc < TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.CacheSeconds)))
            return cached;

        await _gatherLock.WaitAsync();
        try
        {
            cached = _last;
            if (!fresh && cached != null && DateTime.UtcNow - cached.GatheredUtc < TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.CacheSeconds)))
                return cached;

            string self = _identity.NodeId;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in _peers.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
                if (!string.IsNullOrEmpty(n?.Identity?.NodeId) && !n.Identity.NodeId.Equals(self, StringComparison.OrdinalIgnoreCase))
                    ids.Add(n.Identity.NodeId);

            var reports = new ConcurrentBag<NodeReport>
            {
                new NodeReport { NodeId = self, Via = "self", Status = _builder.Build() }
            };
            await Task.WhenAll(ids.Select(async id => reports.Add(await AskAsync(id))));

            var snap = new SwarmSnapshot
            {
                GatheredUtc = DateTime.UtcNow,
                Monitor = self,
                Nodes = reports.OrderBy(r => r.NodeId, StringComparer.Ordinal).ToList(),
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
            var res = await _router.SendRequestAsync(nodeId, Command, "{}",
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
            var endpoints = _peers.GetPeer(nodeId)?.Identity?.SignalingEndpoints ?? new List<string>();
            foreach (var ep in endpoints)
            {
                string host = ep.Split(':')[0];
                if (!(host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]")) continue;
                try
                {
                    var client = _http.CreateClient(HttpClientName);
                    var status = await client.GetFromJsonAsync<NodeStatus>($"http://{ep}{HttpStatusPath}", Json);
                    if (status != null)
                    {
                        report.Status = status; report.Via = "http"; report.Millis = sw.Elapsed.TotalMilliseconds;
                        return report;
                    }
                }
                catch (Exception ex) { report.Error += "; http: " + ex.Message; }
            }
        }
        report.Millis = sw.Elapsed.TotalMilliseconds;
        return report;
    }
}
