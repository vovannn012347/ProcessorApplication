namespace Common.Interfaces.Access;

/// <summary>What a node wants to do (or what we want to do with it).</summary>
public enum AccessPurpose
{
    /// <summary>Open a connection (incoming: it dials us).</summary>
    Connect,
    /// <summary>Keep an existing link, or dial it for work of our own.</summary>
    KeepLink,
    /// <summary>Have a say (weight) in consensus decisions.</summary>
    Vote,
    /// <summary>Have its trust bundles and gossip passed on by us.</summary>
    Relay,
    /// <summary>Exchange jobs and files with us (file transfer, processing).</summary>
    Work,
}

public enum AccessDirection { Any, Inbound, Outbound }

public enum AccessAction { Permit, Deny, Probation }

[Flags]
public enum AccessRights
{
    None = 0,
    Vote = 1,
    Work = 2,
    Relay = 4,
    All = Vote | Work | Relay,
}

/// <summary>
/// Price of getting in while on probation: attempts per 10 rating points below 0 (at least MinAttempts, also for a node
/// rated above 0 that a rule put on probation), each at least MinIntervalSeconds apart, counting reset after ResetMinutes without one.
/// </summary>
public sealed record ProbationTerms(double AttemptsPer10, double MinIntervalSeconds, double ResetMinutes, int MinAttempts = 0);

/// <summary>
/// The answer of the access rules for one node and purpose: the action of the first matching rule, the rights it gives,
/// probation terms if any, and which rule decided (null = no rule matched, built-in policy).
/// </summary>
public sealed record AccessDecision(AccessAction Action, AccessRights Rights, ProbationTerms? Probation, string? RuleRef, string Reason)
{
    /// <summary>
    /// Whether the purpose is allowed. Connect: not denied (probation is settled by the caller counting attempts).
    /// KeepLink: not denied (a node let in on probation keeps its link). Vote and Work: permitted with that right.
    /// Relay: not denied, with the relay right.
    /// </summary>
    public bool Allows(AccessPurpose purpose) => purpose switch
    {
        AccessPurpose.Connect or AccessPurpose.KeepLink => Action != AccessAction.Deny,
        AccessPurpose.Vote => Action == AccessAction.Permit && Rights.HasFlag(AccessRights.Vote),
        AccessPurpose.Work => Action == AccessAction.Permit && Rights.HasFlag(AccessRights.Work),
        AccessPurpose.Relay => Action != AccessAction.Deny && Rights.HasFlag(AccessRights.Relay),
        _ => false,
    };
}

/// <summary>
/// Access rules for other nodes (ACL-like: ordered lists, first matching rule decides; an admin list always first).
/// Provided by the P2P module; other modules (file transfer, processing) ask it before working with a node.
/// </summary>
public interface IAccessPolicy
{
    AccessDecision Decide(string nodeId, AccessPurpose purpose, AccessDirection direction = AccessDirection.Any);
}
