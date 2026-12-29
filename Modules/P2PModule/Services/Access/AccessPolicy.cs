using System.Collections.Concurrent;
using System.Globalization;

using Common.Interfaces.Access;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PModule.Services.Access;

/// <summary>One step of a decision, for the "test a node" box.</summary>
public sealed record AclTraceStep(string List, int Seq, string Outcome);

public interface IAclEvaluator : IAccessPolicy
{
    /// <summary>The decision with every rule looked at and why it matched, did not match or was skipped.</summary>
    (AccessDecision Decision, NodeFacts Facts, List<AclTraceStep> Trace) Explain(string nodeId, AccessPurpose purpose, AccessDirection direction);
    IReadOnlyDictionary<string, AclHit> Hits { get; }
    IReadOnlyCollection<IAclCondition> Conditions { get; }
    IReadOnlyList<string> Actions { get; }
}

/// <summary>
/// Evaluates the access lists like a router ACL: lists in order (admin first), rules by number, the first rule whose
/// conditions all match decides. A rule with a condition or action nobody provides (a removed plugin), or with
/// arguments that make no sense, is skipped - never taken as a match. If no rule matches, the built-in policy applies
/// (rating >= 0: permit with all rights; below 0: probation, relay only), so taking rules or plugins away never makes
/// this node treat others worse than the defaults.
/// </summary>
public class AccessPolicy : IAclEvaluator
{
    private static readonly string[] KnownActions = { AclRule.Allow, AclRule.Deny, AclRule.Pass, AclRule.Probation };

    private readonly IAclStore _store;
    private readonly Lazy<IRatingService> _rating;
    private readonly IPeerTracker _peers;
    private readonly IOptionsMonitor<RatingSettings> _settings;
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly ILogger<AccessPolicy> _logger;
    private readonly Dictionary<string, IAclCondition> _conditions;
    private readonly ConcurrentDictionary<string, AclHit> _hits = new(StringComparer.OrdinalIgnoreCase);
    private readonly INodeIdentityService? _identity;
    private AclDocument? _doc;

    public AccessPolicy(IAclStore store, Lazy<IRatingService> rating, IPeerTracker peers, IEnumerable<IAclCondition> conditions,
        IOptionsMonitor<RatingSettings> settings, IOptionsMonitor<P2PSettings> p2p, ILogger<AccessPolicy> logger,
        INodeIdentityService? identity = null)
    {
        _store = store;
        _rating = rating;
        _peers = peers;
        _settings = settings;
        _p2p = p2p;
        _logger = logger;
        _identity = identity;
        _conditions = new Dictionary<string, IAclCondition>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in conditions)
        {
            if (string.IsNullOrWhiteSpace(c.Kind)) continue;
            if (!_conditions.TryAdd(c.Kind, c))
                _logger.LogWarning("[Access] Two providers for condition '{Kind}'; using the first ({Type}).", c.Kind, _conditions[c.Kind].GetType().Name);
        }
        _store.Changed += () => _doc = null;
    }

    public IReadOnlyDictionary<string, AclHit> Hits => _hits;
    public IReadOnlyCollection<IAclCondition> Conditions => _conditions.Values;
    public IReadOnlyList<string> Actions => KnownActions;

    public AccessDecision Decide(string nodeId, AccessPurpose purpose, AccessDirection direction = AccessDirection.Any)
        => Evaluate(nodeId, purpose, direction, null).Decision;

    public AccessDecision DecideWithRating(string nodeId, AccessPurpose purpose, double rating, double certainty)
        => Evaluate(nodeId, purpose, AccessDirection.Any, null, (rating, certainty), countHit: false).Decision;

    public (AccessDecision Decision, NodeFacts Facts, List<AclTraceStep> Trace) Explain(string nodeId, AccessPurpose purpose, AccessDirection direction)
    {
        var trace = new List<AclTraceStep>();
        var (decision, facts) = Evaluate(nodeId, purpose, direction, trace);
        return (decision, facts, trace);
    }

    private (AccessDecision Decision, NodeFacts Facts) Evaluate(string nodeId, AccessPurpose purpose, AccessDirection direction, List<AclTraceStep>? trace,
        (double Rating, double Certainty)? given = null, bool countHit = true)
    {
        var facts = Facts(nodeId, purpose, direction, given);
        if (IsSelf(nodeId))
            return (new AccessDecision(AccessAction.Permit, AccessRights.All, null, null, "this node"), facts);
        // Unknown actions of a plugin are kept in the file; a rule using one is skipped for that interaction

        var doc = _doc ??= _store.GetDocument();
        foreach (var list in doc.Lists)
        {
            if (!list.Enabled) { trace?.Add(new AclTraceStep(list.Name, 0, "list switched off")); continue; }
            foreach (var rule in list.Rules)
            {
                if (!rule.Enabled) { trace?.Add(new AclTraceStep(list.Name, rule.Seq, "rule switched off")); continue; }
                var (match, why) = Matches(rule, facts);
                if (match != true)
                {
                    trace?.Add(new AclTraceStep(list.Name, rule.Seq, why));
                    continue;
                }
                // Keys are stored in lower case (connect, keeplink, vote, relay, work)
                string value = rule.Interactions != null && rule.Interactions.TryGetValue(purpose.ToString().ToLowerInvariant(), out var v) ? v : AclRule.Pass;
                if (value == AclRule.Pass)
                {
                    trace?.Add(new AclTraceStep(list.Name, rule.Seq, $"matched, but passes {purpose} to the next rule"));
                    continue;
                }
                var decision = ToDecision(list, rule, purpose, value);
                if (decision == null)
                {
                    trace?.Add(new AclTraceStep(list.Name, rule.Seq, $"skipped: '{value}' is not a known value for {purpose}"));
                    continue;
                }
                trace?.Add(new AclTraceStep(list.Name, rule.Seq, $"matched: {value}"));
                if (trace == null && countHit) Hit(decision.RuleRef!);
                return (decision, facts);
            }
        }
        trace?.Add(new AclTraceStep("built-in", 0, "no rule matched: built-in policy"));
        return (BuiltIn(facts), facts);
    }

    private (bool? Match, string Why) Matches(AclRule rule, NodeFacts facts)
    {
        if (rule.Match.Count == 0) return (null, "skipped: no conditions (use 'any' for a catch-all)");
        foreach (var cond in rule.Match)
        {
            if (!_conditions.TryGetValue(cond.Kind ?? string.Empty, out var provider))
                return (null, $"skipped: condition '{cond.Kind}' is not provided");
            bool? m;
            try { m = provider.Matches(facts, cond.Args ?? new Dictionary<string, string>()); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Access] Condition '{Kind}' failed; the rule is skipped.", cond.Kind);
                m = null;
            }
            if (m == null) return (null, $"skipped: condition '{cond.Kind}' cannot be checked with these arguments");
            if (m == false) return (false, $"no match ({cond.Kind})");
        }
        return (true, "match");
    }

    private AccessDecision? ToDecision(AclList list, AclRule rule, AccessPurpose purpose, string value)
    {
        string reference = $"{list.Id}#{rule.Seq}";
        string reason = $"{list.Name} #{rule.Seq}" + (string.IsNullOrWhiteSpace(rule.Comment) ? string.Empty : $": {rule.Comment}");
        var right = purpose switch
        {
            AccessPurpose.Vote => AccessRights.Vote,
            AccessPurpose.Work => AccessRights.Work,
            AccessPurpose.Relay => AccessRights.Relay,
            _ => AccessRights.None,
        };
        return value switch
        {
            AclRule.Allow => new AccessDecision(AccessAction.Permit, right, null, reference, reason),
            AclRule.Deny => new AccessDecision(AccessAction.Deny, AccessRights.None, null, reference, reason),
            AclRule.Probation when purpose == AccessPurpose.Connect =>
                new AccessDecision(AccessAction.Probation, AccessRights.None, Terms(rule.ActionArgs), reference, reason),
            _ => null,   // unknown value (or probation for something other than connect): the rule is skipped for it
        };
    }

    private ProbationTerms Terms(IReadOnlyDictionary<string, string>? args)
    {
        var cfg = _settings.CurrentValue;
        double Num(string name, double fallback)
        {
            if (args != null && args.TryGetValue(name, out var s) &&
                double.TryParse((s ?? string.Empty).Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0)
                return d;
            return fallback;
        }
        return new ProbationTerms(
            Num("attemptsPer10", cfg.ProbationAttemptsPer10),
            Num("minIntervalSeconds", cfg.ProbationMinIntervalSeconds),
            Num("resetMinutes", cfg.ProbationResetMinutes),
            (int)Num("floor", 0));
    }

    /// <summary>No rule decided: the same as the shipped default list.</summary>
    private AccessDecision BuiltIn(NodeFacts facts)
    {
        if (facts.Rating >= _settings.CurrentValue.ProbationThreshold)
            return new AccessDecision(AccessAction.Permit, AccessRights.All, null, null, "built-in: rating at or above the probation line");
        string reason = "built-in: rating below the probation line";
        return facts.Purpose switch
        {
            AccessPurpose.Connect => new AccessDecision(AccessAction.Probation, AccessRights.None, Terms(null), null, reason),
            AccessPurpose.KeepLink or AccessPurpose.Relay => new AccessDecision(AccessAction.Permit, AccessRights.Relay, null, null, reason),
            _ => new AccessDecision(AccessAction.Deny, AccessRights.None, null, null, reason),
        };
    }

    private NodeFacts Facts(string nodeId, AccessPurpose purpose, AccessDirection direction, (double Rating, double Certainty)? given = null)
    {
        double rating = 0, certainty = 0;
        if (given != null) (rating, certainty) = given.Value;
        else if (!string.IsNullOrEmpty(nodeId))
        {
            var opinion = _rating.Value.GetOpinion(nodeId);
            rating = opinion.Rating;
            certainty = opinion.Certainty;
        }
        var roles = (IReadOnlyList<string>?)_peers.GetPeer(nodeId ?? string.Empty)?.Identity?.Roles ?? Array.Empty<string>();
        return new NodeFacts(nodeId ?? string.Empty, rating, string.IsNullOrEmpty(nodeId) ? 0 : certainty,
            _store.GetTags(nodeId ?? string.Empty), roles, direction, purpose);
    }

    private void Hit(string reference)
    {
        var h = _hits.GetOrAdd(reference, _ => new AclHit());
        lock (h.Lock) { h.Hits++; h.LastUtc = DateTime.UtcNow; }
    }

    private bool IsSelf(string nodeId)
    {
        string? self = null;
        try { self = _identity?.NodeId; } catch { }
        if (string.IsNullOrEmpty(self)) self = _p2p.CurrentValue.EnforcedNodeIdentifier;
        return !string.IsNullOrEmpty(self) && string.Equals(self, nodeId, StringComparison.OrdinalIgnoreCase);
    }
}
