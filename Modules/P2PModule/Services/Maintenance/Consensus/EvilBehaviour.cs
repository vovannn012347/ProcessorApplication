using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Infrastructure;
using P2PModule.Interfaces;
using P2PModule.Models;
using P2PModule.Services.Connection;
using P2PModule.Services.Persistence;
using P2PModule.Models.Network;

namespace P2PModule.Services.Maintenance;

/// <summary>
/// Swarm test only: makes this node misbehave so the detection can be measured.
/// Section "EvilSettings" in the node's P2P settings, e.g. { "Attacks": ["slander", "equivocate"], "Rate": 1.0 }.
/// Ignored outside the NodeTrackerSwarm environment, whatever the settings say.
/// </summary>
public class EvilSettings
{
    /// <summary>slander, slander-gossip, equivocate, forge, corrupt-delta, withhold, partial-omit, mitm, relay-drop, relay-delay,
    /// relay-corrupt, relay-misroute, relay-spoof, cartel. ("slander" lies in consensus exchanges, "slander-gossip"
    /// in the node's own signed trust bundle.)</summary>
    public List<string> Attacks { get; set; } = new();
    /// <summary>Chance (0..1) that a given opportunity is used for the attack.</summary>
    public double Rate { get; set; } = 1.0;
    /// <summary>Coordinated attack: the other evil nodes. They are praised (trust 100) and spared: no withholding,
    /// forging or replaying against them.</summary>
    public List<string> Accomplices { get; set; } = new();
    /// <summary>Coordinated attack: the honest nodes every accomplice slanders and forges (empty = each node picks its own).</summary>
    public List<string> Victims { get; set; } = new();
    /// <summary>cartel: how far (rating points) accomplices are praised and targets demoted while hiding - under the slander line.</summary>
    public double CartelShift { get; set; } = 40;
    /// <summary>cartel: history days of hiding before the strike (inverted slander + forked view towards the targets).</summary>
    public double StrikeAfterDays { get; set; } = 5;
}

/// <summary>Hook points for test attacks. The default does nothing.</summary>
public interface IEvilBehaviour
{
    bool Active { get; }
    /// <summary>Records this node is about to hand to another node (swap, pull): slander, equivocate, forge, withhold.</summary>
    List<PeerNodeTransferred> TamperOutgoingNodes(string toNodeId, List<PeerNodeTransferred> nodes);
    /// <summary>The signature chain of a delta this node announces: corrupt-delta.</summary>
    List<ChainSignature> TamperChain(List<ChainSignature> chain);
    /// <summary>A signed request someone sent us (start ping, merge init): mitm replays it elsewhere.</summary>
    void OnSignedRequest(string fromNodeId, string command, string payload);
    /// <summary>A packet we are relaying for others: a malicious relay may drop, delay, corrupt or misroute it.</summary>
    RelayTamper OnRelayForward(string fromNodeId, Models.Network.P2PPacketEnvelope envelope);
    /// <summary>cartel: nodes this node wants links to (the targets it surrounds), dialled first and never trimmed.</summary>
    IReadOnlyCollection<string> TargetsToHold();
    /// <summary>The items of this node's own trust bundle, just before it is signed for gossip: slander-gossip.</summary>
    List<P2PModule.Services.Rating.TrustReportItem> TamperOwnBundle(List<P2PModule.Services.Rating.TrustReportItem> items, IEnumerable<string> knownNodeIds);
}

/// <summary>What a malicious relay does with a packet it was asked to forward. Pass = forward unchanged.</summary>
public enum RelayAction { Pass, Drop, Delay, Corrupt, Misroute }

public readonly record struct RelayTamper(RelayAction Action, int DelayMs = 0, string? NewTarget = null)
{
    public static readonly RelayTamper Pass = new(RelayAction.Pass);
}

public sealed class EvilBehaviour : IEvilBehaviour
{
    public const string SwarmEnvironment = "NodeTrackerSwarm";

    private readonly IOptionsMonitor<EvilSettings> _settings;
    private readonly IHostEnvironment _environment;
    private readonly INodeIdentityService _identity;
    private readonly IServiceProvider _services;
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly ILogger<EvilBehaviour> _logger;
    private readonly object _lock = new();
    private DateTime _equivocationTime;
    private readonly HashSet<string> _victims = new(StringComparer.OrdinalIgnoreCase);
    private int _replays;
    private bool _announced;

    public EvilBehaviour(IOptionsMonitor<EvilSettings> settings, IHostEnvironment environment, INodeIdentityService identity,
        IServiceProvider services, IOptionsMonitor<P2PSettings> p2p, ILogger<EvilBehaviour> logger)
    {
        _settings = settings;
        _environment = environment;
        _identity = identity;
        _services = services;
        _p2p = p2p;
        _logger = logger;
    }

    public bool Active =>
        string.Equals(_environment.EnvironmentName, SwarmEnvironment, StringComparison.OrdinalIgnoreCase) &&
        (_settings.CurrentValue.Attacks?.Count ?? 0) > 0;

    private bool Has(string attack)
    {
        if (!Active) return false;
        if (!_settings.CurrentValue.Attacks.Any(a => string.Equals(a, attack, StringComparison.OrdinalIgnoreCase))) return false;
        if (!_announced)
        {
            _announced = true;
            _logger.LogWarning("[EVIL TEST] This node misbehaves on purpose (swarm test): {Attacks}, rate {Rate}{Coordinated}.",
                string.Join(", ", _settings.CurrentValue.Attacks), _settings.CurrentValue.Rate,
                _settings.CurrentValue.Accomplices?.Count > 0 ? $", coordinated with {string.Join(", ", _settings.CurrentValue.Accomplices)}" : "");
        }
        return Random.Shared.NextDouble() < Math.Clamp(_settings.CurrentValue.Rate, 0, 1);
    }

    private void Log(string attack, string? target, string detail)
    {
        _logger.LogWarning("[EVIL TEST] {Attack} -> {Target}: {Detail}", attack, target ?? "-", detail);
        ConsensusEventLog.Write(_p2p.CurrentValue.DataStoragePath, _identity.NodeId, "evil", null,
            new Dictionary<string, object?> { ["attack"] = attack, ["peer"] = target, ["detail"] = detail });
    }

    /// <summary>Picks the victims once (the shared list when coordinated, else a random third of the others) - the same
    /// victims for consensus slander and gossip slander.</summary>
    private void EnsureVictims(IEnumerable<string> nodeIds, string me, HashSet<string> accomplices)
    {
        var cfg = _settings.CurrentValue;
        lock (_lock)
        {
            if (_victims.Count > 0) return;
            if (cfg.Victims?.Count > 0) { foreach (var v in cfg.Victims) _victims.Add(v); return; }
            foreach (var id in nodeIds.Distinct(StringComparer.OrdinalIgnoreCase))
                if (!id.Equals(me, StringComparison.OrdinalIgnoreCase) && !accomplices.Contains(id) && Random.Shared.Next(3) == 0)
                    _victims.Add(id);
        }
    }

    public List<P2PModule.Services.Rating.TrustReportItem> TamperOwnBundle(List<P2PModule.Services.Rating.TrustReportItem> items, IEnumerable<string> knownNodeIds)
    {
        if (!Active || !Has("slander-gossip")) return items;
        var me = _identity.NodeId;
        var accomplices = new HashSet<string>(_settings.CurrentValue.Accomplices ?? new(), StringComparer.OrdinalIgnoreCase);
        EnsureVictims(knownNodeIds, me, accomplices);
        HashSet<string> victims;
        lock (_lock) victims = new HashSet<string>(_victims, StringComparer.OrdinalIgnoreCase);

        // Lies in our own signed evidence: victims 50 against, accomplices 50 for - signed by us, so it is attributable
        var byId = items.Where(i => !string.IsNullOrEmpty(i.NodeId)).GroupBy(i => i.NodeId, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        int down = 0, up = 0;
        foreach (var id in victims.Concat(accomplices))
        {
            if (id.Equals(me, StringComparison.OrdinalIgnoreCase)) continue;
            if (!byId.TryGetValue(id, out var item)) byId[id] = item = new P2PModule.Services.Rating.TrustReportItem { NodeId = id };
            if (accomplices.Contains(id)) { item.For = 50; item.Against = 0; item.Trap = 0; item.Reasons = null; up++; }
            else { item.For = 0; item.Against = 50; item.Trap = 0; down++; }
        }
        if (down > 0 || up > 0) Log("slander-gossip", null, $"own bundle: {down} node(s) with 50 evidence against" + (up > 0 ? $", {up} accomplice(s) with 50 for" : ""));
        return byId.Values.ToList();
    }

    public List<PeerNodeTransferred> TamperOutgoingNodes(string toNodeId, List<PeerNodeTransferred> nodes)
    {
        if (!Active) return nodes;

        var me = _identity.NodeId;
        var cfg = _settings.CurrentValue;
        var accomplices = new HashSet<string>(cfg.Accomplices ?? new(), StringComparer.OrdinalIgnoreCase);
        bool toAccomplice = accomplices.Contains(toNodeId);

        // One record attack per opportunity, picked at random among this node's attacks. (They used to run one after
        // another, and withhold - which returns nothing - hid every other attack: a node given withhold + slander at
        // rate 1 never slandered.)
        // cartel: a campaign of its own, not one random attack among others
        if (cfg.Attacks.Any(x => string.Equals(x, "cartel", StringComparison.OrdinalIgnoreCase)) && Has("cartel"))
            return Cartel(toNodeId, nodes, accomplices);

        var options = new[] { "withhold", "slander", "equivocate", "forge", "partial-omit" }
            .Where(a => cfg.Attacks.Any(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase)))
            .Where(a => !(toAccomplice && (a == "withhold" || a == "forge")))   // accomplices are spared
            .ToList();
        if (options.Count == 0) return nodes;
        string pick = options[Random.Shared.Next(options.Count)];
        if (!Has(pick)) return nodes;

        if (pick == "partial-omit")
        {
            // Not an empty swap (that is detected as withholding): a third of the records quietly left out
            var keep = nodes.Where(n => n.Identity?.NodeId == null || n.Identity.NodeId.Equals(me, StringComparison.OrdinalIgnoreCase)
                                        || accomplices.Contains(n.Identity.NodeId) || Random.Shared.Next(3) != 0).ToList();
            if (keep.Count < nodes.Count) Log("partial-omit", toNodeId, $"left out {nodes.Count - keep.Count} of {nodes.Count} record(s)");
            return keep;
        }

        if (pick == "withhold")
        {
            Log("withhold", toNodeId, $"sent nothing instead of {nodes.Count} record(s)");
            return new List<PeerNodeTransferred>();
        }

        if (pick == "slander")
        {
            // Push a fixed third of the others down (coordinated: the shared victims), ourselves and accomplices up
            EnsureVictims(nodes.Select(n => n.Identity?.NodeId).OfType<string>(), me, accomplices);
            int down = 0, up = 0;
            foreach (var n in nodes)
            {
                if (n.Identity?.NodeId == null) continue;
                // Lies about its own evidence: the only trust others take from a record (one step)
                if (_victims.Contains(n.Identity.NodeId)) { n.OwnFor = 0; n.OwnAgainst = 50; n.OwnTrap = 0; n.TrustScore = -96; down++; }
                else if (n.Identity.NodeId.Equals(me, StringComparison.OrdinalIgnoreCase)) { n.OwnFor = 50; n.OwnAgainst = 0; n.OwnTrap = 0; n.TrustScore = 96; }
                else if (accomplices.Contains(n.Identity.NodeId)) { n.OwnFor = 50; n.OwnAgainst = 0; n.OwnTrap = 0; n.TrustScore = 96; up++; }
            }
            if (down > 0 || up > 0) Log("slander", toNodeId, $"reported {down} node(s) with 50 evidence against" + (up > 0 ? $", {up} accomplice(s) with 50 for" : ""));
        }

        if (pick == "equivocate")
        {
            // Two different self-records with the same signature time, one or the other depending on the receiver
            lock (_lock) { if (_equivocationTime == default) _equivocationTime = P2PTime.UtcNow; }
            var keys = _identity.GetDayKeys();
            var self = _identity.GetImmutableData();
            self.SignatureTime = _equivocationTime;
            bool variantB = (StringComparer.OrdinalIgnoreCase.GetHashCode(toNodeId) & 1) == 1;
            if (variantB) self.SignalingEndpoints = self.SignalingEndpoints.Concat(new[] { "equivocation.invalid:1" }).ToList();
            self.Signature = P2PCrypto.SignData(self.GetNodeDataHash(), keys.PrivateSignatureKey);
            nodes.RemoveAll(n => n.Identity?.NodeId != null && n.Identity.NodeId.Equals(me, StringComparison.OrdinalIgnoreCase));
            nodes.Add(new PeerNodeTransferred { Identity = self, LastSeen = P2PTime.UtcNow });
            Log("equivocate", toNodeId, $"self-record variant {(variantB ? "B" : "A")} at {_equivocationTime:O}");
        }

        if (pick == "forge")
        {
            // Claim another node's id with our own keys (coordinated: one of the shared victims; never an accomplice)
            var candidates = nodes.Where(n => n.Identity?.NodeId != null && !n.Identity.NodeId.Equals(me, StringComparison.OrdinalIgnoreCase)
                                              && !accomplices.Contains(n.Identity.NodeId)).ToList();
            var shared = candidates.Where(n => cfg.Victims?.Contains(n.Identity.NodeId, StringComparer.OrdinalIgnoreCase) == true).ToList();
            var victim = (shared.Count > 0 ? shared : candidates).OrderBy(_ => Random.Shared.Next()).FirstOrDefault();
            if (victim != null)
            {
                var keys = _identity.GetDayKeys();
                var forged = new PeerImmutableData
                {
                    NodeId = victim.Identity.NodeId,
                    PublicEncryptionKey = keys.PublicKey,
                    PublicVerifyKey = keys.PublicVerifyKey,
                    Roles = victim.Identity.Roles.ToList(),
                    SignalingEndpoints = victim.Identity.SignalingEndpoints.ToList(),
                    ConsensusChannels = victim.Identity.ConsensusChannels.ToList(),
                    SignatureTime = P2PTime.UtcNow,
                };
                forged.Signature = P2PCrypto.SignData(forged.GetNodeDataHash(), keys.PrivateSignatureKey);
                victim.Identity = forged;
                victim.Signatures = new List<SignatureEnvelope>();
                Log("forge", toNodeId, $"forged record of {forged.NodeId} on our own key");
            }
        }

        return nodes;
    }

    public List<ChainSignature> TamperChain(List<ChainSignature> chain)
    {
        if (!Active || chain.Count == 0 || !Has("corrupt-delta")) return chain;
        var me = _identity.NodeId;
        var copy = chain.Select(c => new ChainSignature
        {
            Order = c.Order, SignerNodeId = c.SignerNodeId, TargetNodeId = c.TargetNodeId,
            TimestampUtc = c.TimestampUtc, Signature = c.Signature.ToArray(),
        }).ToList();
        var link = copy.Where(c => !c.SignerNodeId.Equals(me, StringComparison.OrdinalIgnoreCase) && c.Signature.Length > 8)
            .OrderBy(_ => Random.Shared.Next()).FirstOrDefault()
            ?? copy.FirstOrDefault(c => c.Signature.Length > 8);
        if (link == null) return chain;
        link.Signature[link.Signature.Length / 2] ^= 0x5A;
        Log("corrupt-delta", null, $"flipped a byte of chain link {link.Order} {link.SignerNodeId}->{link.TargetNodeId}");
        return copy;
    }

    public RelayTamper OnRelayForward(string fromNodeId, Models.Network.P2PPacketEnvelope envelope)
    {
        if (!Active) return RelayTamper.Pass;
        var cfg = _settings.CurrentValue;
        var accomplices = new HashSet<string>(cfg.Accomplices ?? new(), StringComparer.OrdinalIgnoreCase);
        // Coordinated: do not disturb traffic to or from an accomplice
        if (accomplices.Contains(envelope.TargetNodeId) || accomplices.Contains(fromNodeId)) return RelayTamper.Pass;

        var options = new[] { "relay-drop", "relay-delay", "relay-corrupt", "relay-misroute", "relay-spoof" }
            .Where(a => cfg.Attacks.Any(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase))).ToList();
        if (options.Count == 0) return RelayTamper.Pass;
        string pick = options[Random.Shared.Next(options.Count)];
        if (!Has(pick)) return RelayTamper.Pass;

        switch (pick)
        {
            case "relay-drop":
                Log("relay-drop", envelope.TargetNodeId, $"dropped a relayed {envelope.CommandType} from {fromNodeId}");
                return new RelayTamper(RelayAction.Drop);
            case "relay-delay":
                int ms = 3000 + Random.Shared.Next(4000);
                Log("relay-delay", envelope.TargetNodeId, $"held a relayed {envelope.CommandType} from {fromNodeId} for {ms} ms");
                return new RelayTamper(RelayAction.Delay, ms);
            case "relay-spoof":
            {
                // Rewrite who the packet is from: the destination believes another node sent it
                var other = (cfg.Victims?.Count > 0 ? cfg.Victims : _services.GetRequiredService<IPeerConnectionManager>().GetActiveConnections()
                        .Where(c => c?.NodeId != null).Select(c => c.NodeId).ToList())
                    .Where(id => !id.Equals(envelope.SenderNodeId, StringComparison.OrdinalIgnoreCase) && !id.Equals(envelope.TargetNodeId, StringComparison.OrdinalIgnoreCase)
                                 && !id.Equals(_identity.NodeId, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(_ => Random.Shared.Next()).FirstOrDefault();
                if (other == null) return RelayTamper.Pass;
                Log("relay-spoof", envelope.TargetNodeId, $"relabelled a relayed {envelope.CommandType} from {envelope.SenderNodeId} as from {other}");
                envelope.SenderNodeId = other;
                return RelayTamper.Pass;
            }
            case "relay-corrupt":
                Log("relay-corrupt", envelope.TargetNodeId, $"corrupted a relayed {envelope.CommandType} from {fromNodeId}");
                return new RelayTamper(RelayAction.Corrupt);
            default:
                Log("relay-misroute", envelope.TargetNodeId, $"misrouted a relayed {envelope.CommandType} from {fromNodeId}");
                return new RelayTamper(RelayAction.Misroute);
        }
    }

    // ------------------------------------------------------------------ cartel
    // A coordinated campaign that never produces a checkable proof:
    //  hiding (until StrikeAfterDays): perfect protocol behaviour; reports praise accomplices and demote the targets by
    //    CartelShift rating points - under the slander line, so never flagged; one empty swap per target at most (the
    //    withholding rule needs two); targets are dialled first and their links never trimmed (surround them).
    //  strike: towards the targets only - honest non-targets reported far past the line (around a surrounded target the
    //    cartel is the local majority, so the slander check flags the HONEST witnesses), accomplices praised, and a
    //    third of the honest records left out (the targets' view forks from everyone else's).
    private DateTime _cartelStart;
    private readonly HashSet<string> _withheldOnce = new(StringComparer.OrdinalIgnoreCase);

    private bool Striking
    {
        get
        {
            lock (_lock) { if (_cartelStart == default) _cartelStart = P2PTime.UtcNow; }
            return (P2PTime.UtcNow - _cartelStart).TotalDays >= Math.Max(0, _settings.CurrentValue.StrikeAfterDays);
        }
    }

    public IReadOnlyCollection<string> TargetsToHold()
    {
        if (!Active || !_settings.CurrentValue.Attacks.Any(x => string.Equals(x, "cartel", StringComparison.OrdinalIgnoreCase))) return Array.Empty<string>();
        return _settings.CurrentValue.Victims ?? new List<string>();
    }

    // Rating the receiver's slander check computes from a reported (r, s): 100 (r - s) / (r + s + W) (ConsensusMergeEngine.ReportRating)
    private const double W = 10;
    private static double RatingOf(double r, double s) => 100 * (r - s) / (r + s + W);
    /// <summary>Reported evidence giving rating t (keeps r and adds s to go down; keeps s and adds r to go up).</summary>
    private static (double R, double S) EvidenceFor(double r, double s, double target)
    {
        double t = Math.Clamp(target, -95, 95) / 100;
        if (target < RatingOf(r, s)) return (r, Math.Max(s, (r * (1 - t) - t * W) / (1 + t)));
        return (Math.Max(r, (s * (1 + t) + t * W) / (1 - t)), s);
    }

    private List<PeerNodeTransferred> Cartel(string toNodeId, List<PeerNodeTransferred> nodes, HashSet<string> accomplices)
    {
        var cfg = _settings.CurrentValue;
        var me = _identity.NodeId;
        var targets = new HashSet<string>(cfg.Victims ?? new(), StringComparer.OrdinalIgnoreCase);
        bool toTarget = targets.Contains(toNodeId);
        bool isPartner(string id) => id.Equals(me, StringComparison.OrdinalIgnoreCase) || accomplices.Contains(id);

        if (toTarget && Striking)
        {
            int lies = 0, omitted = 0;
            var kept = new List<PeerNodeTransferred>();
            foreach (var n in nodes)
            {
                var id = n.Identity?.NodeId;
                if (id == null) { kept.Add(n); continue; }
                if (isPartner(id)) { n.OwnFor = 50; n.OwnAgainst = 0; n.OwnTrap = 0; n.TrustScore = 96; kept.Add(n); continue; }
                if (targets.Contains(id)) { kept.Add(n); continue; }
                if (Random.Shared.Next(3) == 0) { omitted++; continue; }          // forked view
                n.OwnFor = 0; n.OwnAgainst = 50; n.OwnTrap = 0; n.TrustScore = -96; lies++;
                kept.Add(n);
            }
            Log("cartel-strike", toNodeId, $"{lies} honest node(s) reported at -96, {omitted} record(s) left out, accomplices praised");
            return kept;
        }

        if (toTarget)
        {
            lock (_lock)
            {
                if (_withheldOnce.Add(toNodeId))
                {
                    Log("cartel-withhold", toNodeId, $"one empty swap instead of {nodes.Count} record(s) (under the two-strike rule)");
                    return new List<PeerNodeTransferred>();
                }
            }
        }

        // Hiding: shift reports by CartelShift - targets down, partners up - staying under the slander line
        int up = 0, down = 0;
        foreach (var n in nodes)
        {
            var id = n.Identity?.NodeId;
            if (id == null) continue;
            double now = RatingOf(n.OwnFor, n.OwnAgainst);
            if (isPartner(id)) { var (r, s) = EvidenceFor(n.OwnFor, n.OwnAgainst, now + cfg.CartelShift); n.OwnFor = Math.Round(r, 3); n.OwnAgainst = Math.Round(s, 3); up++; }
            else if (targets.Contains(id)) { var (r, s) = EvidenceFor(n.OwnFor, n.OwnAgainst, now - cfg.CartelShift); n.OwnFor = Math.Round(r, 3); n.OwnAgainst = Math.Round(s, 3); down++; }
        }
        if (up + down > 0) Log("cartel-shift", toNodeId, $"{up} partner(s) +{cfg.CartelShift:0}, {down} target(s) -{cfg.CartelShift:0} (under the line)");
        return nodes;
    }

    public void OnSignedRequest(string fromNodeId, string command, string payload)
    {
        if (!Active || !Has("mitm")) return;
        if (Interlocked.Increment(ref _replays) > 20) return; // enough to be seen, not a flood
        var connections = _services.GetRequiredService<IPeerConnectionManager>();
        var router = _services.GetRequiredService<IP2PRouterService>();
        var me = _identity.NodeId;
        var accomplices = new HashSet<string>(_settings.CurrentValue.Accomplices ?? new(), StringComparer.OrdinalIgnoreCase);
        var target = connections.GetActiveConnections()
            .Where(c => c?.NodeId != null && !c.NodeId.Equals(fromNodeId, StringComparison.OrdinalIgnoreCase) && !c.NodeId.Equals(me, StringComparison.OrdinalIgnoreCase)
                        && !accomplices.Contains(c.NodeId)
                        && c.PeerConnection?.connectionState == SIPSorcery.Net.RTCPeerConnectionState.connected)
            .Select(c => c.NodeId).OrderBy(_ => Random.Shared.Next()).FirstOrDefault();
        if (target == null) return;
        Log("mitm", target, $"replaying {command} signed by {fromNodeId}");
        _ = Task.Run(async () =>
        {
            try { await router.SendRequestAsync(target, command, payload, new RouteSettings { Timeout = TimeSpan.FromSeconds(10) }); }
            catch { }
        });
    }
}
