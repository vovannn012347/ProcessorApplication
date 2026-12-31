using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Common.Interfaces.Access;

using P2PModule.Configuration;
using P2PModule.Models;
using P2PModule.Interfaces;
using P2PModule.Services.Persistence;

namespace P2PModule.Services.Rating;

/// <summary>What happened with a node, as evidence about it.</summary>
public enum TrustEvent
{
    /// <summary>Handshake / double-blind challenge passed: r += 1 (at most once per peer per cooldown, default one history day).</summary>
    Handshake,
    /// <summary>Double-blind challenge failed: s += ChallengeFailedWeight (3).</summary>
    ChallengeFailed,
    /// <summary>Protocol misbehaviour attributable to the sender (replay, unproven key change, malformed or withheld data): s += 1.</summary>
    Misbehaviour,
    /// <summary>Trust scores far from the median of the other reporters: s += 1.</summary>
    Slander,
    /// <summary>Cryptographic proof checked by this node itself (forgery, equivocation, relayed signed request): s_trap += K.</summary>
    Trapdoor,
    /// <summary>Served a delta whose signature fails against a key we know: s += BadDeltaWeight (5).</summary>
    BadDelta,
    /// <summary>Accepted a merge and sent no records, again: s += WithholdWeight (2).</summary>
    Withheld,
}

/// <summary>Subjective-logic opinion about a node: b + d + u = 1.</summary>
public readonly record struct TrustOpinion(double Belief, double Disbelief, double Uncertainty, double For, double Against)
{
    /// <summary>Rating -100..100 = 100 (b - d).</summary>
    public double Rating => 100.0 * (Belief - Disbelief);
    /// <summary>Certainty 0..1 = 1 - u.</summary>
    public double Certainty => 1.0 - Uncertainty;
}

/// <summary>Own evidence about one node, as passed to other nodes.</summary>
public class TrustReportItem
{
    public string NodeId { get; set; } = string.Empty;
    public double For { get; set; }
    public double Against { get; set; }
    public double Trap { get; set; }
    /// <summary>Why the evidence against is there (own observations only, newest kinds first). Signed with the bundle;
    /// an explanation for nodes that never saw it themselves, it does not change any rating by itself.</summary>
    public List<TrustReason>? Reasons { get; set; }
}

/// <summary>One kind of problem a node saw from another: how often, how much evidence against it added, on which days.</summary>
public class TrustReason
{
    public string Kind { get; set; } = string.Empty;
    public int Count { get; set; }
    public double Weight { get; set; }
    public string First { get; set; } = string.Empty;   // yyyy-MM-dd (history day)
    public string Last { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;    // the latest reason, as logged
    /// <summary>A proof anyone can check without trusting the reporter (Kind "Equivocation": JSON array of the node's
    /// own self-signed records with the same signature time and different content). Empty for opinion reasons.</summary>
    public string? Proof { get; set; }
}

/// <summary>Checks self-contained proofs carried in reasons.</summary>
public static class TrustProof
{
    public const string Equivocation = "Equivocation";

    public static string EquivocationProof(IEnumerable<PeerImmutableData> versions) =>
        System.Text.Json.JsonSerializer.Serialize(versions.Take(2).ToList());

    /// <summary>Two records of <paramref name="nodeId"/> signed by the same key for the same time, with different
    /// content, both signatures valid: the node's own key signed both, so it is proof against the node itself.</summary>
    public static bool VerifyEquivocation(string nodeId, string? proof)
    {
        if (string.IsNullOrEmpty(proof) || proof.Length > 64_000) return false;
        List<PeerImmutableData>? v;
        try { v = System.Text.Json.JsonSerializer.Deserialize<List<PeerImmutableData>>(proof); } catch { return false; }
        if (v == null || v.Count < 2) return false;
        var a = v[0]; var b = v[1];
        if (a == null || b == null) return false;
        if (!a.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase) || !b.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.PublicVerifyKey.Length == 0 || !a.PublicVerifyKey.AsSpan().SequenceEqual(b.PublicVerifyKey)) return false;
        if (a.SignatureTime != b.SignatureTime) return false;
        var ha = a.GetNodeDataHash(); var hb = b.GetNodeDataHash();
        if (ha.AsSpan().SequenceEqual(hb)) return false;
        try
        {
            return P2PModule.Infrastructure.P2PCrypto.TestSignature(ha, a.PublicVerifyKey, a.Signature) &&
                   P2PModule.Infrastructure.P2PCrypto.TestSignature(hb, b.PublicVerifyKey, b.Signature);
        }
        catch { return false; }
    }
}

/// <summary>A reason as we know it: ours, or from a reporter's signed bundle.</summary>
public readonly record struct KnownReason(string Reporter, bool Own, TrustReason Reason);

public interface IRatingService
{
    /// <summary>Records one event as evidence about a node (and in the journal).</summary>
    void Record(string nodeId, TrustEvent ev, string reason, double weight = 1.0);

    /// <summary>A cryptographic proof we checked ourselves (Trapdoor evidence), kept with the reason so it travels in
    /// our bundle and other nodes can check it too. A proof already recorded for that node is not counted again.</summary>
    void RecordProven(string nodeId, string kind, string reason, string proof);

    /// <summary>
    /// A reporter's own evidence about a subject. Stored per reporter (a newer report replaces the older one) and
    /// discounted by our trust in the reporter when the opinion is formed. An increase of the reporter's trapdoor
    /// evidence is an accusation we cannot check ourselves: Burn Both Ends.
    /// </summary>
    void RecordReport(string reporterId, string subjectId, double evidenceFor, double evidenceAgainst, double trap, string via);

    /// <summary>
    /// An accusation we cannot verify: subject s += w * b_accuser per accusation, accuser s += w_stake * (0.5 + 0.5 u_accuser).
    /// (With a proof we check ourselves, use Record(..., TrustEvent.Trapdoor, ...) instead: the accuser loses nothing.)
    /// </summary>
    void ApplyBurnBothEndsAccusation(string accuserNodeId, string accusedNodeId, int accusations, string reason);

    /// <summary>One comparison of a node's reported opinion with the other voters' (agreed = within the line or backed
    /// by our own evidence). Feeds its opinion agreement, not its rating.</summary>
    void RecordAgreement(string sourceId, bool agreed);

    /// <summary>Opinion agreement 0..1 (1 = in our group / never compared). Scales its reports' weight and our preference for it.</summary>
    double GetAgreement(string nodeId);

    /// <summary>Whom we prefer to contact first (mesh slots, consensus partners, wake-up sync): (rating + 100) / 200 x agreement.
    /// Only an order: what is allowed is still up to the access rules and probation.</summary>
    double GetPreference(string nodeId);

    /// <summary>Removes every report a node gave us (a source caught slandering): the damage to its victims goes at once.
    /// Returns how many subjects had a report from it.</summary>
    int DropReportsFrom(string reporterId, string reason);

    /// <summary>Removes one reporter's report on one subject (a report that contradicts what we saw ourselves).</summary>
    void DropReport(string reporterId, string subjectId, string reason);

    /// <summary>Our opinion: own evidence plus (optionally) other nodes' discounted reports.</summary>
    TrustOpinion GetOpinion(string nodeId, bool includeReports = true);

    /// <summary>Own evidence only (what we may tell other nodes), decayed to now.</summary>
    TrustReportItem GetOwnEvidence(string nodeId);

    /// <summary>Own evidence about every node we have any on (for exchanging with peers).</summary>
    List<TrustReportItem> GetOwnReports();

    /// <summary>Why a node's rating is down: our own reasons plus those other nodes signed into their bundles
    /// (what a newcomer that never saw the node can read). Newest first.</summary>
    List<KnownReason> GetReasons(string nodeId);

    /// <summary>Rating -100..100 with administrative overrides applied (if asked).</summary>
    double GetEffectiveTrustScore(string nodeId, bool applyOverrides = true);

    /// <summary>Whether links to the node may stay (and we dial it for work): the access rules do not deny it.</summary>
    bool IsConnectivityValid(string nodeId, bool applyOverrides = true);

    /// <summary>
    /// An incoming connection attempt, as the access rules decide: permit, deny, or probation - then the node has to
    /// come back AttemptsPer10 times per 10 points below 0 (at -100: 50 times with the default), spaced out.
    /// </summary>
    bool AdmitInbound(string nodeId);

    /// <summary>How many spaced attempts a node at this rating needs to be let in on default terms.</summary>
    int RequiredAttempts(double rating);

    /// <summary>Whether we pass this node's bundles and gossip on (access rules: relay right).</summary>
    bool MayRelay(string nodeId);

    /// <summary>Whether the access rules let this node vote (and so start a consensus run); an unknown node at 0 may.</summary>
    bool MayVote(string nodeId);

    /// <summary>Weight of a node's say in consensus decisions: its belief b >= 0; 0 for unknown nodes and nodes on probation.</summary>
    double GetConsensusWeight(string nodeId);

    /// <summary>
    /// A consensus run started by <paramref name="originId"/> (once per run, by ticket key). Each node's scheduled run
    /// (daily window, 23:00 UTC) is free once per epoch; every other run costs indirect evidence against its starter:
    /// ExtraStartBasePrice × 2^(extra runs anybody started this epoch). A starter that would fall below the probation
    /// line by paying is refused (Allowed = false) and not charged.
    /// </summary>
    ConsensusStartCharge ChargeConsensusStart(string originId, string runKey, DateTime startedUtc, bool onTime);

    /// <summary>Takes in a verified signed bundle (newer than the one held for its origin) and records its items as reports.</summary>
    bool AcceptBundle(TrustBundle bundle);

    /// <summary>Bundles held (newest per origin, not too old), for passing on.</summary>
    List<TrustBundle> GetBundles();

    int GetNodeHistoricalSeniority(string nodeId);
    void PruneHistory(string nodeId);
}

/// <summary>
/// Evidence-based reputation (subjective logic, binomial opinions).
/// For each node X this node keeps its own evidence r (for), s (against), s_trap (cryptographic proofs, K each),
/// all decaying exponentially, plus the reports of other nodes (their own r, s about X; one step only).
///   b = R/(R+S+W), d = S/(R+S+W), u = W/(R+S+W);  rating = 100 (b - d);  weight in consensus = b.
/// A report from B is discounted by our own opinion of B (from our own evidence only, never from what others say
/// about B): b' = b_B b, d' = b_B d, u' = d_B + u_B + b_B u, back to evidence r' = W b'/u', s' = W d'/u'.
/// A node nobody trusts therefore has no say, whatever it reports (Sybils of one trust network weigh nothing in another).
/// Timeouts and dropped connections are not evidence.
/// </summary>
public class RatingService : IRatingService
{
    private readonly IPeerTracker _peerTracker;
    private readonly Lazy<IAccessPolicy>? _policy;
    private readonly IOptionsMonitor<RatingSettings> _settings;
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly ILogger<RatingService> _logger;
    private readonly RatingJournal _journal;
    private readonly ConcurrentDictionary<string, DateTime> _lastPositive = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Probation> _inboundAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TrustBundle> _bundles = new(StringComparer.OrdinalIgnoreCase);
    private readonly INodeIdentityService? _identity;
    private readonly object _chainLock = new();
    private Dictionary<string, (TrustOpinion Trust, HashSet<string> Path)>? _chain;
    private DateTime _chainAt;
    private bool _bundlesLoaded;

    public RatingService(
        ILogger<RatingService> logger,
        IOptionsMonitor<RatingSettings> settings,
        IPeerTracker peerTracker,
        IOptionsMonitor<P2PSettings> p2p,
        INodeIdentityService? identity = null,
        Lazy<IAccessPolicy>? policy = null)
    {
        _logger = logger;
        _settings = settings;
        _peerTracker = peerTracker;
        _policy = policy;
        _p2p = p2p;
        _identity = identity;
        _journal = new RatingJournal(() => _p2p.CurrentValue.DataStoragePath, () => _settings.CurrentValue.KeepFullJournal, logger);
    }

    private string SelfId
    {
        get
        {
            string? id = null;
            try { id = _identity?.NodeId; } catch { }
            return !string.IsNullOrEmpty(id) ? id : _p2p.CurrentValue.EnforcedNodeIdentifier ?? string.Empty;
        }
    }
    private double W => Math.Max(0.01, _settings.CurrentValue.UncertaintyWeight);

    // ---------------------------------------------------------------- evidence

    public void Record(string nodeId, TrustEvent ev, string reason, double weight = 1.0)
    {
        if (string.IsNullOrEmpty(nodeId) || IsSelf(nodeId) || weight <= 0) return;
        var cfg = _settings.CurrentValue;
        var now = P2PTime.UtcNow;

        if (ev == TrustEvent.Handshake)
        {
            // A reconnecting node (or one farming handshakes) does not collect evidence faster than the cooldown
            var cooldown = TimeSpan.FromMinutes(Math.Max(0, cfg.PositiveEvidenceCooldownMinutes));
            if (_lastPositive.TryGetValue(nodeId, out var last) && now - last < cooldown) return;
            _lastPositive[nodeId] = now;
        }

        double dFor = 0, dAgainst = 0, dTrap = 0;
        switch (ev)
        {
            case TrustEvent.Handshake: dFor = Math.Min(1.0, weight); break;
            case TrustEvent.Trapdoor: dTrap = Math.Max(0, cfg.TrapdoorWeight) * weight; break;
            case TrustEvent.ChallengeFailed: dAgainst = Math.Max(0, cfg.ChallengeFailedWeight) * weight; break;
            case TrustEvent.BadDelta: dAgainst = Math.Max(0, cfg.BadDeltaWeight) * weight; break;
            case TrustEvent.Withheld: dAgainst = Math.Max(0, cfg.WithholdWeight) * weight; break;
            default: dAgainst = weight; break;
        }

        double before = 0, after = 0;
        _peerTracker.UpdateEvidence(nodeId, st =>
        {
            before = OpinionLocked(nodeId, st, true).Rating;
            DecayLocked(st, now);
            st.EvidenceFor += dFor;
            st.EvidenceAgainst += dAgainst;
            st.EvidenceTrap += dTrap;
            if (dAgainst + dTrap > 0) AddReasonLocked(st, _reasonKindOverride ?? ev.ToString(), dAgainst + dTrap, reason, now, _reasonProof);
            after = OpinionLocked(nodeId, st, true).Rating;
            return after;
        });

        Log(nodeId, ev.ToString(), reason, null, dFor, dAgainst + dTrap, before, after);
    }

    public void RecordReport(string reporterId, string subjectId, double evidenceFor, double evidenceAgainst, double trap, string via)
    {
        if (string.IsNullOrEmpty(reporterId) || string.IsNullOrEmpty(subjectId)) return;
        if (reporterId.Equals(subjectId, StringComparison.OrdinalIgnoreCase) || IsSelf(reporterId) || IsSelf(subjectId)) return;
        evidenceFor = Sane(evidenceFor);
        evidenceAgainst = Sane(evidenceAgainst);
        trap = Sane(trap);
        var now = P2PTime.UtcNow;
        var cfg = _settings.CurrentValue;

        int accusations = 0;
        double before = 0, after = 0;
        bool changed = false;
        _peerTracker.UpdateEvidence(subjectId, st =>
        {
            before = OpinionLocked(subjectId, st, true).Rating;
            st.Reports.TryGetValue(reporterId, out var prev);
            if (prev != null)
            {
                // Only new proofs count as new accusations; a report repeating the same trap evidence is not news
                double k = Math.Max(1, cfg.TrapdoorWeight);
                if (trap > prev.Trap + k / 2) accusations = (int)Math.Round((trap - prev.Trap) / k);
                changed = Math.Abs(prev.For - evidenceFor) > 0.01 || Math.Abs(prev.Against - evidenceAgainst) > 0.01 || accusations > 0;
            }
            else
            {
                accusations = trap >= Math.Max(1, cfg.TrapdoorWeight) / 2 ? (int)Math.Round(trap / Math.Max(1, cfg.TrapdoorWeight)) : 0;
                changed = evidenceFor > 0 || evidenceAgainst > 0 || accusations > 0;
            }
            st.Reports[reporterId] = new TrustReport { For = evidenceFor, Against = evidenceAgainst, Trap = Math.Max(trap, prev?.Trap ?? 0), ReceivedUtc = now };
            // Reports past their age no longer count: drop them from the state too
            foreach (var old in st.Reports.Where(kv => (now - kv.Value.ReceivedUtc).TotalDays > Math.Max(0.1, cfg.ReportMaxAgeDays)).Select(kv => kv.Key).ToList())
                st.Reports.Remove(old);
            after = OpinionLocked(subjectId, st, true).Rating;
            return after;
        });

        if (changed)
            Log(subjectId, "Report", via, reporterId, evidenceFor, evidenceAgainst, before, after);
        if (accusations > 0)
            ApplyBurnBothEndsAccusation(reporterId, subjectId, accusations, $"{reporterId} reports {accusations} proof(s) we cannot check ({via})");
    }

    public void ApplyBurnBothEndsAccusation(string accuserNodeId, string accusedNodeId, int accusations, string reason)
    {
        if (string.IsNullOrEmpty(accusedNodeId) || string.IsNullOrEmpty(accuserNodeId) || accusations <= 0) return;
        if (accuserNodeId.Equals(accusedNodeId, StringComparison.OrdinalIgnoreCase) || IsSelf(accusedNodeId)) return;
        var cfg = _settings.CurrentValue;
        var accuser = GetOpinion(accuserNodeId, includeReports: false);
        var now = P2PTime.UtcNow;

        // The accused: as much as we believe the accuser (an accuser we don't trust changes nothing)
        double against = Math.Max(0, cfg.UnprovenAccusationWeight) * accuser.Belief * accusations;
        if (against > 0)
        {
            double b0 = 0, b1 = 0;
            _peerTracker.UpdateEvidence(accusedNodeId, st =>
            {
                b0 = OpinionLocked(accusedNodeId, st, true).Rating;
                DecayLocked(st, now);
                st.EvidenceIndirect += against;
                b1 = OpinionLocked(accusedNodeId, st, true).Rating;
                return b1;
            });
            Log(accusedNodeId, "Accused", reason, accuserNodeId, 0, against, b0, b1);
        }

        // The accuser stakes some of its own standing: more when we know little about it
        if (!IsSelf(accuserNodeId))
        {
            double stake = Math.Max(0, cfg.AccuserStake) * (0.5 + 0.5 * accuser.Uncertainty) * accusations;
            double a0 = 0, a1 = 0;
            _peerTracker.UpdateEvidence(accuserNodeId, st =>
            {
                a0 = OpinionLocked(accuserNodeId, st, true).Rating;
                DecayLocked(st, now);
                st.EvidenceIndirect += stake;
                a1 = OpinionLocked(accuserNodeId, st, true).Rating;
                return a1;
            });
            Log(accuserNodeId, "AccuserStake", reason, null, 0, stake, a0, a1);
        }
    }

    // ---------------------------------------------------------------- opinions

    public TrustOpinion GetOpinion(string nodeId, bool includeReports = true)
    {
        if (string.IsNullOrEmpty(nodeId)) return Opinion(0, 0);
        var st = _peerTracker.GetPeerIndex(nodeId);
        if (st == null) return Opinion(0, 0);
        lock (st) return OpinionLocked(nodeId, st, includeReports);
    }

    public TrustReportItem GetOwnEvidence(string nodeId)
    {
        var item = new TrustReportItem { NodeId = nodeId };
        var st = string.IsNullOrEmpty(nodeId) ? null : _peerTracker.GetPeerIndex(nodeId);
        if (st == null) return item;
        lock (st)
        {
            var (r, s, trap, _) = DecayedOwn(st, P2PTime.UtcNow);
            item.For = Math.Round(r, 4);
            item.Against = Math.Round(s, 4);
            item.Trap = Math.Round(trap, 4);
            var reasons = LiveReasons(st, P2PTime.UtcNow);
            if (reasons.Count > 0 && item.Against + item.Trap > 0.001)
                item.Reasons = reasons.Select(r => new TrustReason { Kind = r.Kind, Count = r.Count, Weight = r.Weight, First = r.First, Last = r.Last, Text = r.Text, Proof = r.Proof }).ToList();
        }
        return item;
    }

    private const int MaxReasonKinds = 6;
    private const int MaxReasonAgeDays = 14;

    [ThreadStatic] private static string? _reasonKindOverride;
    [ThreadStatic] private static string? _reasonProof;

    public void RecordProven(string nodeId, string kind, string reason, string proof)
    {
        if (string.IsNullOrEmpty(nodeId) || IsSelf(nodeId) || string.IsNullOrEmpty(proof)) return;
        string hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(proof)));
        bool seen = false;
        _peerTracker.UpdateEvidence(nodeId, st =>
        {
            if (st.ProofHashes.Contains(hash)) seen = true;
            else { st.ProofHashes.Add(hash); if (st.ProofHashes.Count > 50) st.ProofHashes.RemoveAt(0); }
            return OpinionLocked(nodeId, st, true).Rating;
        });
        if (seen) return;   // same proof: counted once
        _reasonKindOverride = kind; _reasonProof = proof;
        try { Record(nodeId, TrustEvent.Trapdoor, reason); }
        finally { _reasonKindOverride = null; _reasonProof = null; }
    }

    private static void AddReasonLocked(NodePersistentState st, string kind, double weight, string text, DateTime now, string? proof = null)
    {
        string day = now.ToString("yyyy-MM-dd");
        var r = st.Reasons.FirstOrDefault(x => x.Kind == kind);
        if (r == null) { r = new TrustReason { Kind = kind, First = day }; st.Reasons.Add(r); }
        r.Count++;
        r.Weight = Math.Round(r.Weight + weight, 3);
        r.Last = day;
        r.Text = text.Length > 140 ? text[..140] : text;
        if (!string.IsNullOrEmpty(proof)) r.Proof = proof;
        st.Reasons.Sort((a, b) => string.CompareOrdinal(b.Last, a.Last));
        if (st.Reasons.Count > MaxReasonKinds) st.Reasons.RemoveRange(MaxReasonKinds, st.Reasons.Count - MaxReasonKinds);
    }

    private static List<TrustReason> LiveReasons(NodePersistentState st, DateTime now)
    {
        string oldest = now.AddDays(-MaxReasonAgeDays).ToString("yyyy-MM-dd");
        return st.Reasons.Where(r => string.CompareOrdinal(r.Last, oldest) >= 0).ToList();
    }

    public List<KnownReason> GetReasons(string nodeId)
    {
        var list = new List<KnownReason>();
        if (string.IsNullOrEmpty(nodeId)) return list;
        var st = _peerTracker.GetPeerIndex(nodeId);
        if (st != null) lock (st) foreach (var r in LiveReasons(st, P2PTime.UtcNow)) list.Add(new KnownReason(SelfId, true, r));
        foreach (var b in GetBundles())
        {
            if (b.Origin.Equals(nodeId, StringComparison.OrdinalIgnoreCase) || IsSelf(b.Origin)) continue;
            var item = b.Items.FirstOrDefault(i => i.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase));
            if (item?.Reasons == null) continue;
            foreach (var r in item.Reasons.Take(MaxReasonKinds)) list.Add(new KnownReason(b.Origin, false, r));
        }
        return list.OrderByDescending(k => k.Reason.Last, StringComparer.Ordinal).ThenByDescending(k => k.Reason.Weight).ToList();
    }

    public List<TrustReportItem> GetOwnReports()
    {
        var list = new List<TrustReportItem>();
        foreach (var peer in _peerTracker.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
        {
            string? id = peer?.Identity?.NodeId;
            if (string.IsNullOrEmpty(id) || IsSelf(id)) continue;
            var own = GetOwnEvidence(id);
            if (own.For + own.Against + own.Trap > 0.001) list.Add(own);
        }
        return list;
    }

    public double GetEffectiveTrustScore(string nodeId, bool applyOverrides = true)
    {
        // Admins no longer change ratings: they say what to do with a node (access rules, tags)
        double effective = GetOpinion(nodeId).Rating;

        // Keep the runtime peer cache in step, so pages and sorting see the current value
        var runtimePeer = _peerTracker.GetPeer(nodeId, historic: false);
        if (runtimePeer != null) runtimePeer.TrustScore = effective;
        return effective;
    }

    /// <summary>The access rules' answer (or the built-in policy when there are none, e.g. in tests).</summary>
    private AccessDecision Decide(string nodeId, AccessPurpose purpose, AccessDirection direction = AccessDirection.Any)
    {
        if (_policy != null) return _policy.Value.Decide(nodeId, purpose, direction);
        var cfg = _settings.CurrentValue;
        if (GetOpinion(nodeId).Rating >= cfg.ProbationThreshold)
            return new AccessDecision(AccessAction.Permit, AccessRights.All, null, null, "built-in");
        return purpose switch
        {
            AccessPurpose.Connect => new AccessDecision(AccessAction.Probation, AccessRights.None,
                new ProbationTerms(cfg.ProbationAttemptsPer10, cfg.ProbationMinIntervalSeconds, cfg.ProbationResetMinutes), null, "built-in"),
            AccessPurpose.KeepLink or AccessPurpose.Relay => new AccessDecision(AccessAction.Permit, AccessRights.Relay, null, null, "built-in"),
            _ => new AccessDecision(AccessAction.Deny, AccessRights.None, null, null, "built-in"),
        };
    }

    public bool IsConnectivityValid(string nodeId, bool applyOverrides = true) =>
        Decide(nodeId, AccessPurpose.KeepLink).Allows(AccessPurpose.KeepLink);

    public bool MayRelay(string nodeId) => Decide(nodeId, AccessPurpose.Relay).Allows(AccessPurpose.Relay);

    public bool MayVote(string nodeId) => IsSelf(nodeId) || Decide(nodeId, AccessPurpose.Vote).Allows(AccessPurpose.Vote);

    public int RequiredAttempts(double rating)
    {
        var cfg = _settings.CurrentValue;
        return RequiredAttempts(rating, new ProbationTerms(cfg.ProbationAttemptsPer10, cfg.ProbationMinIntervalSeconds, cfg.ProbationResetMinutes));
    }

    private int RequiredAttempts(double rating, ProbationTerms terms)
    {
        double below = Math.Max(0, _settings.CurrentValue.ProbationThreshold - rating);   // points below the line
        int byRating = below <= 0 ? 0 : (int)Math.Ceiling(below / 10.0 * Math.Max(0.1, terms.AttemptsPer10));
        return Math.Max(1, Math.Max(byRating, terms.MinAttempts));
    }

    public bool AdmitInbound(string nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return false;
        var decision = Decide(nodeId, AccessPurpose.Connect, AccessDirection.Inbound);
        if (decision.Action == AccessAction.Deny)
        {
            _logger.LogInformation("[Rating] Incoming connection from {NodeId} refused by access rule {Rule}.", nodeId, decision.Reason);
            return false;
        }
        if (decision.Action == AccessAction.Permit) return true;

        // Probation: not a no, a time investment. Attempts count only when spaced out; a pause too long starts over.
        var cfg = _settings.CurrentValue;
        var terms = decision.Probation ?? new ProbationTerms(cfg.ProbationAttemptsPer10, cfg.ProbationMinIntervalSeconds, cfg.ProbationResetMinutes);
        double rating = GetOpinion(nodeId).Rating;
        int need = RequiredAttempts(rating, terms);
        var now = DateTime.UtcNow;
        var minGap = TimeSpan.FromSeconds(Math.Max(0, terms.MinIntervalSeconds));
        var reset = TimeSpan.FromMinutes(Math.Max(1, terms.ResetMinutes));
        var p = _inboundAttempts.GetOrAdd(nodeId, _ => new Probation());
        int count;
        bool counted;
        lock (p)
        {
            if (p.Count > 0 && now - p.LastCounted > reset) p.Count = 0;
            counted = p.Count == 0 || now - p.LastCounted >= minGap;
            if (counted) { p.Count++; p.LastCounted = now; }
            count = p.Count;
            if (count >= need) p.Count = 0;   // let in; coming back later (still on probation) costs the same again
        }
        bool admitted = count >= need;
        if (counted)
            _logger.LogInformation("[Rating] Incoming connection from {NodeId} on probation (rating {Rating:F1}, {Rule}): attempt {Count} of {Need}{Result}.",
                nodeId, rating, decision.Reason, count, need, admitted ? ", let in" : ", not yet");
        return admitted;
    }

    private sealed class Probation
    {
        public int Count;
        public DateTime LastCounted;
    }

    private readonly ConcurrentDictionary<string, DateTime> _seenRuns = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _epochLock = new();
    private DateTime _epochStart = DateTime.MinValue;
    private int _epochPaidRuns;
    private readonly HashSet<string> _epochFreeUsed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Start of the consensus epoch containing <paramref name="utc"/>: from the daily window (22:55 UTC) to the next one.</summary>
    public static DateTime ConsensusEpochStart(DateTime utc)
    {
        var start = utc.Date.AddHours(P2PModule.Services.Maintenance.ConsensusInitiatorHostedService.TargetScheduledHourUtc).AddMinutes(-5);
        return utc >= start ? start : start.AddDays(-1);
    }

    public ConsensusStartCharge ChargeConsensusStart(string originId, string runKey, DateTime startedUtc, bool onTime)
    {
        if (string.IsNullOrEmpty(originId) || IsSelf(originId)) return new ConsensusStartCharge(true, 0, 0);
        var now = P2PTime.UtcNow;
        var cfg = _settings.CurrentValue;
        var epoch = ConsensusEpochStart(now);

        double price;
        int paidBefore;
        lock (_epochLock)
        {
            if (_seenRuns.ContainsKey(runKey)) return new ConsensusStartCharge(true, 0, -1);   // this run is already counted
            foreach (var old in _seenRuns.Where(kv => now - kv.Value > TimeSpan.FromDays(2)).Select(kv => kv.Key).ToList()) _seenRuns.TryRemove(old, out _);
            if (epoch != _epochStart) { _epochStart = epoch; _epochPaidRuns = 0; _epochFreeUsed.Clear(); }

            // The scheduled run: free, once per starter per epoch (scheduled starts of several nodes merge into one run)
            if (onTime && ConsensusEpochStart(startedUtc) == epoch && !_epochFreeUsed.Contains(originId))
            {
                _epochFreeUsed.Add(originId);
                _seenRuns[runKey] = now;
                return new ConsensusStartCharge(true, 0, 0);
            }

            // Any other run: the price doubles with every extra run anybody started this epoch
            paidBefore = _epochPaidRuns;
            price = Math.Max(0.1, cfg.ExtraStartBasePrice) * Math.Pow(2, Math.Min(30, paidBefore));

            // The starter must be able to pay: after paying it must still be at or above the probation line here
            var st = _peerTracker.GetPeerIndex(originId);
            double afterIfPaid;
            if (st == null) afterIfPaid = Opinion(0, price).Rating;
            else lock (st)
            {
                DecayLocked(st, now);
                st.EvidenceIndirect += price;
                afterIfPaid = OpinionLocked(originId, st, true).Rating;
                st.EvidenceIndirect -= price;
            }
            if (afterIfPaid < cfg.ProbationThreshold)
            {
                Log(originId, "ExtraConsensusStartRefused", $"tried to start an extra consensus run it cannot pay for (price {price:0.##}, run {paidBefore + 1} this epoch, rating would fall to {afterIfPaid:0.#})",
                    null, 0, 0, afterIfPaid, afterIfPaid);
                return new ConsensusStartCharge(false, price, paidBefore + 1);
            }
            _seenRuns[runKey] = now;
            _epochPaidRuns++;
        }

        double before = 0, after = 0;
        _peerTracker.UpdateEvidence(originId, st =>
        {
            before = OpinionLocked(originId, st, true).Rating;
            DecayLocked(st, now);
            st.EvidenceIndirect += price;
            after = OpinionLocked(originId, st, true).Rating;
            return after;
        });
        Log(originId, "ExtraConsensusStart", $"started an extra consensus run (run {paidBefore + 1} beyond the scheduled one this epoch{(onTime ? ", in the daily window but not its first" : ", outside the daily window")})",
            null, 0, price, before, after);
        return new ConsensusStartCharge(true, price, paidBefore + 1);
    }

    public double GetConsensusWeight(string nodeId)
    {
        if (IsSelf(nodeId)) return 1.0;
        if (!Decide(nodeId, AccessPurpose.Vote).Allows(AccessPurpose.Vote)) return 0.0;
        return Math.Max(0.0, GetOpinion(nodeId).Belief);
    }

    // ---------------------------------------------------------------- signed bundles, trust chains

    public bool AcceptBundle(TrustBundle bundle)
    {
        if (bundle == null || string.IsNullOrEmpty(bundle.Origin) || IsSelf(bundle.Origin)) return false;
        LoadBundles();
        var cfg = _settings.CurrentValue;
        if ((P2PTime.UtcNow - bundle.CreatedUtc).TotalDays > Math.Max(0.1, cfg.ReportMaxAgeDays)) return false;
        if (bundle.CreatedUtc > P2PTime.UtcNow + P2PTime.Tolerance(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(30))) return false;   // from the future: refused
        if (_bundles.TryGetValue(bundle.Origin, out var held) && held.CreatedUtc >= bundle.CreatedUtc) return false;
        _bundles[bundle.Origin] = bundle;
        foreach (var item in bundle.Items)
        {
            if (string.IsNullOrEmpty(item?.NodeId)) continue;
            RecordReport(bundle.Origin, item.NodeId, item.For, item.Against, item.Trap, "bundle");
            // Proofs inside the reasons: checked here, they become our own evidence (nobody to trust - the node's
            // own signatures prove it), and travel on in our bundle
            foreach (var r in item.Reasons ?? new List<TrustReason>())
                if (r.Kind == TrustProof.Equivocation && !IsSelf(item.NodeId) && TrustProof.VerifyEquivocation(item.NodeId, r.Proof))
                    RecordProven(item.NodeId, TrustProof.Equivocation, $"equivocation proof from {bundle.Origin}'s bundle, checked here", r.Proof!);
        }
        lock (_chainLock) _chain = null;
        SaveBundles();
        return true;
    }

    public List<TrustBundle> GetBundles()
    {
        LoadBundles();
        double maxAge = Math.Max(0.1, _settings.CurrentValue.ReportMaxAgeDays);
        var now = P2PTime.UtcNow;
        foreach (var old in _bundles.Where(kv => (now - kv.Value.CreatedUtc).TotalDays > maxAge).Select(kv => kv.Key).ToList())
            _bundles.TryRemove(old, out _);
        return _bundles.Values.ToList();
    }

    /// <summary>
    /// Trust in nodes we have no evidence of our own on, along chains of signed bundles: from our own opinion of B,
    /// through B's bundle item about C (ω_A:C = ω_A:B ⊗ ω_B:C), and so on, at most TrustChainMaxHops hops; the best
    /// chain (highest belief) per node, with the nodes it passes through. Cached for 30 s.
    /// </summary>
    private Dictionary<string, (TrustOpinion Trust, HashSet<string> Path)> ChainTrust()
    {
        lock (_chainLock)
        {
            if (_chain != null && DateTime.UtcNow - _chainAt < TimeSpan.FromSeconds(30)) return _chain;
        }
        LoadBundles();
        var now = P2PTime.UtcNow;
        var best = new Dictionary<string, (TrustOpinion Trust, HashSet<string> Path)>(StringComparer.OrdinalIgnoreCase);
        var frontier = new List<string>();
        foreach (var peer in _peerTracker.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
        {
            string? id = peer?.Identity?.NodeId;
            if (string.IsNullOrEmpty(id) || IsSelf(id)) continue;
            var st = _peerTracker.GetPeerIndex(id);
            if (st == null) continue;
            var own = OwnOpinionLocked(st, now);
            if (own.For + own.Against <= 0 || own.Belief <= 0) continue;
            best[id] = (own, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id });
            frontier.Add(id);
        }
        int hops = Math.Max(1, _settings.CurrentValue.TrustChainMaxHops);
        for (int hop = 1; hop < hops && frontier.Count > 0; hop++)
        {
            var next = new List<string>();
            foreach (var via in frontier)
            {
                if (!_bundles.TryGetValue(via, out var bundle)) continue;
                var viaTrust = best[via];
                if (!MayVouch(via, viaTrust.Trust)) continue;        // no vote right: not a link in a chain either
                foreach (var item in bundle.Items)
                {
                    if (string.IsNullOrEmpty(item?.NodeId) || IsSelf(item.NodeId) || viaTrust.Path.Contains(item.NodeId)) continue;
                    var said = Opinion(item.For, item.Against + item.Trap);
                    var (r2, s2) = Discount(viaTrust.Trust, said.For, said.Against);
                    var chained = Opinion(r2, s2);
                    if (chained.Belief <= 0) continue;
                    if (best.TryGetValue(item.NodeId, out var have) && have.Trust.Belief >= chained.Belief) continue;
                    best[item.NodeId] = (chained, new HashSet<string>(viaTrust.Path, StringComparer.OrdinalIgnoreCase) { item.NodeId });
                    next.Add(item.NodeId);
                }
            }
            frontier = next;
        }
        lock (_chainLock)
        {
            _chain = best;
            _chainAt = DateTime.UtcNow;
        }
        return best;
    }

    private string BundleFile => Path.Combine(_p2p.CurrentValue.DataStoragePath ?? "./Module_Data/P2P", "rating_journal", "bundles.json");

    private void LoadBundles()
    {
        if (_bundlesLoaded) return;
        _bundlesLoaded = true;
        try
        {
            if (!File.Exists(BundleFile)) return;
            var list = System.Text.Json.JsonSerializer.Deserialize<List<TrustBundle>>(File.ReadAllText(BundleFile));
            foreach (var b in list ?? new List<TrustBundle>()) if (!string.IsNullOrEmpty(b.Origin)) _bundles[b.Origin] = b;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "[Rating] Could not read held bundles."); }
    }

    private void SaveBundles()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BundleFile)!);
            File.WriteAllText(BundleFile, System.Text.Json.JsonSerializer.Serialize(_bundles.Values.ToList()));
        }
        catch (Exception ex) { _logger.LogDebug(ex, "[Rating] Could not save held bundles."); }
    }

    public int GetNodeHistoricalSeniority(string nodeId)
    {
        var peerIndex = _peerTracker.GetPeerIndex(nodeId);
        return peerIndex?.IndexEpochs.Count ?? 0;
    }

    public void PruneHistory(string nodeId) => _lastPositive.TryRemove(nodeId, out _);

    // ---------------------------------------------------------------- math

    /// <summary>Opinion of X from its state (caller holds X's lock). Reporters' states are read under their own locks.</summary>
    private TrustOpinion OpinionLocked(string nodeId, NodePersistentState st, bool includeReports)
    {
        var now = P2PTime.UtcNow;
        var cfg = _settings.CurrentValue;
        var (r, s, trap, indirect) = DecayedOwn(st, now);
        double R = r, S = s + trap + indirect;

        if (includeReports && st.Reports.Count > 0)
        {
            double maxAge = Math.Max(0.1, cfg.ReportMaxAgeDays);
            double repR = 0, repS = 0, repW = 0;
            foreach (var (reporter, rep) in st.Reports)
            {
                if (reporter.Equals(nodeId, StringComparison.OrdinalIgnoreCase)) continue;
                double ageDays = (now - rep.ReceivedUtc).TotalDays;
                if (ageDays > maxAge) continue;
                double rr = rep.For * Math.Exp(-Math.Max(0, cfg.PositiveDecayPerDay) * Math.Max(0, ageDays));
                double ss = rep.Against * Math.Exp(-Math.Max(0, cfg.NegativeDecayPerDay) * Math.Max(0, ageDays));
                if (rr + ss <= 0) continue;

                // Our trust in the reporter: our own evidence on it if we have any; otherwise the best chain of
                // signed bundles leading to it, as long as that chain does not pass through the node being rated
                // (it must not vouch for the ones who report on it). Read without the reporter's lock (plain numbers):
                // taking a second lock here could deadlock with the reverse case.
                var rst = _peerTracker.GetPeerIndex(reporter);
                if (ReferenceEquals(rst, st)) continue;
                TrustOpinion trustInReporter = rst == null ? default : OwnOpinionLocked(rst, now);
                if (rst == null || trustInReporter.For + trustInReporter.Against <= 0)
                {
                    if (!ChainTrust().TryGetValue(reporter, out var chain) || chain.Path.Contains(nodeId)) continue;
                    trustInReporter = chain.Trust;
                }
                if (trustInReporter.Belief <= 0) continue;
                // Below the probation line (or denied "vote" by the access rules): its reports do not count with us.
                // Its bundles are still relayed; other nodes judge it for themselves.
                if (!MayVouch(reporter, trustInReporter)) continue;

                // Another opinion group's word counts less (agreement 1 = fully, 0.5 = half)
                var (dr, ds) = Discount(trustInReporter, rr, ss);
                double agree = AgreementOf(rst ?? st, now);
                if (rst == null) agree = 1;
                repR += dr * agree;
                repS += ds * agree;
                repW += agree;
            }
            // Averaging fusion (default): the reporters mostly witness the same thing (the node being online), so all
            // their reports together count like about one more witness - the agreement-weighted mean of their
            // discounted evidence - not one more per reporter (20 reporters were 20x the evidence; a cartel's reports
            // added up the same way). Cumulative: the old sum, for comparison runs.
            bool cumulative = string.Equals(cfg.ReportFusion, "cumulative", StringComparison.OrdinalIgnoreCase);
            double div = cumulative ? 1 : Math.Max(1, repW);
            R += repR / div;
            S += repS / div;
        }
        return Opinion(R, S);
    }

    private TrustOpinion OwnOpinionLocked(NodePersistentState st, DateTime now)
    {
        var (r, s, trap, indirect) = DecayedOwn(st, now);
        return Opinion(r, s + trap + indirect);
    }

    /// <summary>Discounting of a report (r, s) by our opinion of its reporter, back to evidence.</summary>
    private (double For, double Against) Discount(TrustOpinion reporter, double r, double s)
    {
        double w = W;
        double n = r + s + w;
        double b = r / n, d = s / n, u = w / n;
        double b2 = reporter.Belief * b;
        double d2 = reporter.Belief * d;
        double u2 = reporter.Disbelief + reporter.Uncertainty + reporter.Belief * u;
        if (u2 <= 1e-9) return (0, 0);
        return (w * b2 / u2, w * d2 / u2);
    }

    private TrustOpinion Opinion(double r, double s)
    {
        double w = W;
        double rp = Damp(Math.Max(0, r));
        double n = rp + Math.Max(0, s) + w;
        return new TrustOpinion(rp / n, Math.Max(0, s) / n, w / n, r, s);
    }

    /// <summary>Positive evidence with diminishing returns: k·ln(1 + r/k) (k = PositiveEvidenceLogScale; 0 = linear).</summary>
    private double Damp(double r)
    {
        double k = _settings.CurrentValue.PositiveEvidenceLogScale;
        return k > 0 ? k * Math.Log(1 + r / k) : r;
    }

    /// <summary>
    /// Whether a node's word counts with us: the access rules' "vote" right, judged on the trust we computed for it
    /// without reports (own evidence or a chain of bundles), so the check does not recurse into the rating.
    /// </summary>
    public void RecordAgreement(string sourceId, bool agreed)
    {
        if (string.IsNullOrEmpty(sourceId) || IsSelf(sourceId)) return;
        var cfg = _settings.CurrentValue;
        var now = P2PTime.UtcNow;
        _peerTracker.UpdateEvidence(sourceId, st =>
        {
            var (a, d) = DecayedAgreement(st, now, cfg);
            st.AgreementFor = a + (agreed ? 1 : 0);
            st.AgreementAgainst = d + (agreed ? 0 : 1);
            st.AgreementUpdated = now;
            return OpinionLocked(sourceId, st, true).Rating;
        });
    }

    public double GetAgreement(string nodeId)
    {
        var st = string.IsNullOrEmpty(nodeId) ? null : _peerTracker.GetPeerIndex(nodeId);
        return st == null ? 1 : AgreementOf(st, P2PTime.UtcNow);
    }

    public double GetPreference(string nodeId) =>
        IsSelf(nodeId) ? 1 : Math.Clamp((GetOpinion(nodeId).Rating + 100) / 200, 0, 1) * GetAgreement(nodeId);

    private static (double A, double D) DecayedAgreement(NodePersistentState st, DateTime now, RatingSettings cfg)
    {
        double days = st.AgreementUpdated == DateTime.MinValue ? 0 : Math.Max(0, (now - st.AgreementUpdated).TotalDays);
        double k = Math.Exp(-Math.Max(0, cfg.AgreementDecayPerDay) * days);
        return (st.AgreementFor * k, st.AgreementAgainst * k);
    }

    private double AgreementOf(NodePersistentState st, DateTime now)
    {
        var cfg = _settings.CurrentValue;
        var (a, d) = DecayedAgreement(st, now, cfg);
        double p = Math.Max(0.01, cfg.AgreementPrior);
        return (a + p) / (a + d + p);
    }

    public void DropReport(string reporterId, string subjectId, string reason)
    {
        if (string.IsNullOrEmpty(reporterId) || string.IsNullOrEmpty(subjectId)) return;
        double before = 0, after = 0; bool had = false;
        _peerTracker.UpdateEvidence(subjectId, st =>
        {
            before = OpinionLocked(subjectId, st, true).Rating;
            had = st.Reports.Remove(reporterId);
            after = OpinionLocked(subjectId, st, true).Rating;
            return after;
        });
        if (had && Math.Abs(after - before) > 0.05) Log(subjectId, "ReportDropped", reason, reporterId, 0, 0, before, after);
    }

    public int DropReportsFrom(string reporterId, string reason)
    {
        if (string.IsNullOrEmpty(reporterId)) return 0;
        int dropped = 0;
        foreach (var subjectId in _peerTracker.GetEvidenceNodeIds())
        {
            double before = 0, after = 0; bool had = false;
            _peerTracker.UpdateEvidence(subjectId, st =>
            {
                before = OpinionLocked(subjectId, st, true).Rating;
                had = st.Reports.Remove(reporterId);
                after = OpinionLocked(subjectId, st, true).Rating;
                return after;
            });
            if (!had) continue;
            dropped++;
            if (Math.Abs(after - before) > 0.05) Log(subjectId, "ReportDropped", reason, reporterId, 0, 0, before, after);
        }
        return dropped;
    }

    private bool MayVouch(string nodeId, TrustOpinion trust)
    {
        if (IsSelf(nodeId)) return true;
        if (_policy != null) return _policy.Value.DecideWithRating(nodeId, AccessPurpose.Vote, trust.Rating, trust.Certainty).Allows(AccessPurpose.Vote);
        return trust.Rating >= _settings.CurrentValue.ProbationThreshold;
    }

    private (double R, double S, double Trap, double Indirect) DecayedOwn(NodePersistentState st, DateTime now)
    {
        var cfg = _settings.CurrentValue;
        double days = st.EvidenceUpdated == DateTime.MinValue ? 0 : Math.Max(0, (now - st.EvidenceUpdated).TotalDays);
        return (st.EvidenceFor * Math.Exp(-Math.Max(0, cfg.PositiveDecayPerDay) * days),
                st.EvidenceAgainst * Math.Exp(-Math.Max(0, cfg.NegativeDecayPerDay) * days),
                st.EvidenceTrap * Math.Exp(-Math.Max(0, cfg.TrapdoorDecayPerDay) * days),
                st.EvidenceIndirect * Math.Exp(-Math.Max(0, cfg.NegativeDecayPerDay) * days));
    }

    private void DecayLocked(NodePersistentState st, DateTime now)
    {
        var (r, s, trap, indirect) = DecayedOwn(st, now);
        st.EvidenceFor = r;
        st.EvidenceAgainst = s;
        st.EvidenceTrap = trap;
        st.EvidenceIndirect = indirect;
        st.EvidenceUpdated = now;
    }

    private static double Sane(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 100000) : 0;

    private bool IsSelf(string nodeId) => !string.IsNullOrEmpty(SelfId) && nodeId.Equals(SelfId, StringComparison.OrdinalIgnoreCase);

    private void Log(string nodeId, string kind, string reason, string? from, double dFor, double dAgainst, double before, double after)
    {
        _logger.LogInformation("[Rating] {NodeId}: {Kind} ({Reason}){From} r+{For:F2} s+{Against:F2}; rating {Before:F1} -> {After:F1}",
            nodeId, kind, reason, from == null ? string.Empty : $" from {from}", dFor, dAgainst, before, after);
        P2PModule.Services.Maintenance.ConsensusEventLog.WriteRating(_p2p.CurrentValue.DataStoragePath, SelfId, nodeId, after - before, after);
        _journal.Write(nodeId, kind, reason, from, dFor, dAgainst, before, after, GetOpinion(nodeId));
    }
}

/// <summary>Outcome of a consensus start: whether the run may go on here, what its starter paid (or would have to), which extra run of the epoch it is (0 = free, -1 = already counted).</summary>
public readonly record struct ConsensusStartCharge(bool Allowed, double Price, int ExtraRunNumber);
