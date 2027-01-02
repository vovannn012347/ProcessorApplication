using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Infrastructure;
using P2PModule.Interfaces;
using P2PModule.Services.Connection;
using P2PModule.Services.Persistence;

namespace P2PModule.Services.Rating;

/// <summary>
/// Trust reports outside the daily consensus. Every ReportExchangeMinutes this node signs a bundle of its OWN
/// evidence and swaps bundles with each handshaked neighbour: each side says which bundles (origin, time) it holds,
/// the other sends the newer ones it has, its own fresh bundle included. Bundles travel on unchanged (signed by their
/// origin), so observations reach nodes far away and a node in a corner cannot be talked down by its few neighbours
/// alone. How much a bundle counts is up to each receiver: its trust in the origin (own evidence, or a chain of signed
/// bundles), discounted at every hop (RatingService).
/// </summary>
public class TrustReportExchangeService : BackgroundService
{
    public const string Command = "TrustBundles";
    private const int MaxBundles = 500;
    private const int MaxItems = 1000;

    private readonly IRatingService _rating;
    private readonly IP2PRouterService _router;
    private readonly IPeerConnectionManager _connections;
    private readonly IPeerTracker _peerTracker;
    private readonly INodeIdentityService _identity;
    private readonly IOptionsMonitor<RatingSettings> _settings;
    private readonly ILogger<TrustReportExchangeService> _logger;
    private readonly P2PModule.Services.Maintenance.IEvilBehaviour? _evil;   // swarm test only (slander-gossip)

    public TrustReportExchangeService(IRatingService rating, IP2PRouterService router, IPeerConnectionManager connections,
        IPeerTracker peerTracker, INodeIdentityService identity, IOptionsMonitor<RatingSettings> settings,
        ILogger<TrustReportExchangeService> logger, P2PModule.Services.Maintenance.IEvilBehaviour? evil = null)
    {
        _evil = evil;
        _rating = rating;
        _router = router;
        _connections = connections;
        _peerTracker = peerTracker;
        _identity = identity;
        _settings = settings;
        _logger = logger;
    }

    private sealed class Payload
    {
        /// <summary>Origin -> CreatedUtc ticks of the bundle the sender holds.</summary>
        public Dictionary<string, long> Have { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<TrustBundle> Bundles { get; set; } = new();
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

        _ownBundle = null;   // a fresh signature each round
        int taken = 0;
        foreach (var nodeId in neighbours)
        {
            if (ct.IsCancellationRequested) break;
            // We say what we hold and give our own bundle; the neighbour answers with what is newer on its side
            var request = new Payload { Have = Digest() };
            var own = OwnBundle();
            if (own != null) request.Bundles.Add(own);
            var result = await _router.SendRequestAsync(nodeId, Command, JsonSerializer.Serialize(request),
                new RouteSettings { Timeout = TimeSpan.FromSeconds(30), CancellationToken = ct });
            if (!result.IsSuccess || string.IsNullOrEmpty(result.Payload)) continue;   // a timeout is not evidence
            taken += Take(nodeId, result.Payload);
        }
        _logger.LogDebug("[Trust Reports] Swapped bundles with {Count} neighbour(s); {Taken} new bundle(s) taken in.", neighbours.Count, taken);
    }

    private Task<string> HandleAsync(string senderNodeId, Models.Network.P2PPacketEnvelope frame, CancellationToken ct)
    {
        Payload? request = null;
        try { request = JsonSerializer.Deserialize<Payload>(frame.SerializedPayload ?? string.Empty); } catch { }
        if (request != null) Take(senderNodeId, request);

        var answer = new Payload { Have = Digest() };
        var theirs = request?.Have ?? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var own = OwnBundle();
        foreach (var b in (own == null ? _rating.GetBundles() : _rating.GetBundles().Append(own)))
        {
            if (b.Origin.Equals(senderNodeId, StringComparison.OrdinalIgnoreCase)) continue;
            if (theirs.TryGetValue(b.Origin, out var ticks) && ticks >= b.CreatedUtc.Ticks) continue;
            if (!ReferenceEquals(b, own) && !_rating.MayRelay(b.Origin)) continue;   // access rules: no relay right
            answer.Bundles.Add(b);
            if (answer.Bundles.Count >= MaxBundles) break;
        }
        return Task.FromResult(JsonSerializer.Serialize(answer));
    }

    private Dictionary<string, long> Digest()
    {
        var have = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in _rating.GetBundles()) have[b.Origin] = b.CreatedUtc.Ticks;
        return have;
    }

    private int Take(string fromNodeId, string json)
    {
        Payload? payload = null;
        try { payload = JsonSerializer.Deserialize<Payload>(json); } catch { }
        return payload == null ? 0 : Take(fromNodeId, payload);
    }

    private int Take(string fromNodeId, Payload payload)
    {
        int n = 0, bad = 0;
        foreach (var bundle in (payload.Bundles ?? new List<TrustBundle>()).Take(MaxBundles))
        {
            if (bundle?.Items == null || bundle.Items.Count > MaxItems) continue;
            var check = Verify(bundle);
            if (check == Check.Bad) { bad++; continue; }
            if (check == Check.Unknown) continue;   // origin's key not known (yet): neither used nor passed on
            if (_rating.AcceptBundle(bundle)) n++;
        }
        if (bad > 0)
        {
            // Only a bundle whose origin's key we know and whose signature fails is evidence of tampering by the
            // one who passed it on; bundles of origins we cannot check yet are just skipped
            _logger.LogWarning("[Trust Reports] {From} passed on {Bad} bundle(s) whose signature fails.", fromNodeId, bad);
            _rating.Record(fromNodeId, TrustEvent.Misbehaviour, $"passed on {bad} trust bundle(s) with a failing signature");
        }
        return n;
    }

    private enum Check { Valid, Unknown, Bad }

    /// <summary>
    /// The bundle's key must be the origin's current verify key as we know it, and the signature must hold.
    /// Bad only when we know the key and the signature fails (evidence against whoever passed it on). A bundle from
    /// an origin whose key we do not know, or that has rotated its key since, cannot be checked: Unknown.
    /// </summary>
    private Check Verify(TrustBundle bundle)
    {
        if (string.IsNullOrEmpty(bundle.Origin) || bundle.VerifyKey == null || bundle.VerifyKey.Length == 0 ||
            bundle.Signature == null || bundle.Signature.Length == 0) return Check.Unknown;
        var known = _peerTracker.GetPeer(bundle.Origin)?.Identity?.PublicVerifyKey;
        if (known == null || known.Length == 0 || !known.AsSpan().SequenceEqual(bundle.VerifyKey)) return Check.Unknown;
        try { return P2PCrypto.TestSignature(bundle.ContentHash(), bundle.VerifyKey, bundle.Signature) ? Check.Valid : Check.Bad; }
        catch { return Check.Bad; }
    }

    private TrustBundle? _ownBundle;
    private TrustBundle? OwnBundle()
    {
        if (_ownBundle != null && DateTime.UtcNow - _ownBundle.CreatedUtc < TimeSpan.FromMinutes(1)) return _ownBundle;
        try
        {
            var keys = _identity.GetDayKeys();
            var bundle = new TrustBundle
            {
                Origin = _identity.NodeId,
                CreatedUtc = P2PTime.UtcNow,
                VerifyKey = keys.PublicVerifyKey,
                Items = _rating.GetOwnReports().Take(MaxItems).ToList(),
            };
            if (_evil?.Active == true)
                bundle.Items = _evil.TamperOwnBundle(bundle.Items,
                    _peerTracker.GetLastSeenNodes((a, b) => 0).Select(p => p.Identity?.NodeId).OfType<string>().Concat(_peerTracker.GetEvidenceNodeIds())).Take(MaxItems).ToList();
            bundle.Signature = P2PCrypto.SignData(bundle.ContentHash(), keys.PrivateSignatureKey);
            return _ownBundle = bundle;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Trust Reports] Could not sign our own bundle.");
            return null;
        }
    }
}
