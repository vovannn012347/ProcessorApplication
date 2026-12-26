using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Interfaces;
using P2PModule.Services.Connection;

namespace P2PModule.Services.Rating;

/// <summary>
/// Trust reports outside the daily consensus: every ReportExchangeMinutes this node sends its OWN evidence about the
/// nodes it knows to each handshaked neighbour and takes the neighbour's own evidence in return. Only direct
/// neighbours, never passed on: what a neighbour tells is its own observation (one step), and how much it counts is
/// decided by our trust in that neighbour (RatingService discounting).
/// </summary>
public class TrustReportExchangeService : BackgroundService
{
    public const string Command = "TrustReports";
    private const int MaxItems = 1000;

    private readonly IRatingService _rating;
    private readonly IP2PRouterService _router;
    private readonly IPeerConnectionManager _connections;
    private readonly IOptionsMonitor<RatingSettings> _settings;
    private readonly ILogger<TrustReportExchangeService> _logger;

    public TrustReportExchangeService(IRatingService rating, IP2PRouterService router, IPeerConnectionManager connections,
        IOptionsMonitor<RatingSettings> settings, ILogger<TrustReportExchangeService> logger)
    {
        _rating = rating;
        _router = router;
        _connections = connections;
        _settings = settings;
        _logger = logger;
    }

    private sealed class Payload
    {
        public List<TrustReportItem> Reports { get; set; } = new();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _router.RegisterCommandHandler(Command, HandleAsync);
        try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); } catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            double minutes = _settings.CurrentValue.ReportExchangeMinutes;
            if (minutes > 0)
            {
                try { await ExchangeWithNeighboursAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "[Trust Reports] Exchange round failed.");
                }
            }
            try { await Task.Delay(TimeSpan.FromMinutes(minutes > 0 ? Math.Max(0.1, minutes) : 5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ExchangeWithNeighboursAsync(CancellationToken ct)
    {
        var neighbours = _connections.GetActiveConnections()
            .Where(c => c != null && c.IsHandshaked && !string.IsNullOrEmpty(c.NodeId))
            .Select(c => c.NodeId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (neighbours.Count == 0) return;

        var own = _rating.GetOwnReports();
        int taken = 0;
        foreach (var nodeId in neighbours)
        {
            if (ct.IsCancellationRequested) break;
            var mine = new Payload { Reports = own.Where(r => !r.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase)).Take(MaxItems).ToList() };
            var result = await _router.SendRequestAsync(nodeId, Command, JsonSerializer.Serialize(mine),
                new RouteSettings { Timeout = TimeSpan.FromSeconds(20), CancellationToken = ct });
            if (!result.IsSuccess || string.IsNullOrEmpty(result.Payload)) continue;   // a timeout is not evidence
            taken += Take(nodeId, result.Payload);
        }
        _logger.LogDebug("[Trust Reports] Exchanged own evidence with {Count} neighbour(s); {Taken} report(s) taken in.", neighbours.Count, taken);
    }

    private Task<string> HandleAsync(string senderNodeId, Models.Network.P2PPacketEnvelope frame, CancellationToken ct)
    {
        Take(senderNodeId, frame.SerializedPayload);
        var mine = new Payload
        {
            Reports = _rating.GetOwnReports().Where(r => !r.NodeId.Equals(senderNodeId, StringComparison.OrdinalIgnoreCase)).Take(MaxItems).ToList()
        };
        return Task.FromResult(JsonSerializer.Serialize(mine));
    }

    private int Take(string reporterId, string? json)
    {
        if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(reporterId)) return 0;
        Payload? payload = null;
        try { payload = JsonSerializer.Deserialize<Payload>(json); } catch { }
        if (payload?.Reports == null) return 0;
        int n = 0;
        foreach (var r in payload.Reports.Take(MaxItems))
        {
            if (string.IsNullOrEmpty(r?.NodeId)) continue;
            _rating.RecordReport(reporterId, r.NodeId, r.For, r.Against, r.Trap, "exchange");
            n++;
        }
        return n;
    }
}
