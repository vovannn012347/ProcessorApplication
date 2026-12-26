using System.Text.Json.Serialization;

using Common.Interfaces.Access;

namespace P2PModule.Services.Access;

/// <summary>All access lists, in evaluation order. The list with id "admin" is always first.</summary>
public class AclDocument
{
    public int Version { get; set; } = 1;
    public List<AclList> Lists { get; set; } = new();
    /// <summary>Old admin overrides (overrides.json) have been turned into tags.</summary>
    public bool OverridesMigrated { get; set; }
}

public class AclList
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public List<AclRule> Rules { get; set; } = new();
}

/// <summary>One line of a list: all conditions must match; then the action decides.</summary>
public class AclRule
{
    public int Seq { get; set; }
    public bool Enabled { get; set; } = true;
    public string Comment { get; set; } = string.Empty;
    public List<AclCondition> Match { get; set; } = new();
    /// <summary>permit, deny, probation (or an action a plugin provides).</summary>
    public string Action { get; set; } = "permit";
    public Dictionary<string, string> ActionArgs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>vote, work, relay.</summary>
    public List<string> Rights { get; set; } = new();
}

public class AclCondition
{
    public string Kind { get; set; } = string.Empty;
    public Dictionary<string, string> Args { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>What a condition can look at.</summary>
public sealed record NodeFacts(
    string NodeId,
    double Rating,
    double Certainty,
    IReadOnlySet<string> Tags,
    IReadOnlyList<string> Roles,
    AccessDirection Direction,
    AccessPurpose Purpose);

/// <summary>An argument a condition takes, so the editor can draw a field for it.</summary>
public sealed record AclArgSpec(string Name, string Label, string Type = "text", string? Placeholder = null, IReadOnlyList<string>? Choices = null);

/// <summary>
/// A kind of condition rules can use. Built-in ones (node, tag, rating, certainty, direction, purpose, role, any) are
/// registered by the P2P module; plugins add more through DI. A rule using a kind nobody provides is skipped.
/// </summary>
public interface IAclCondition
{
    string Kind { get; }
    string DisplayName { get; }
    IReadOnlyList<AclArgSpec> Args { get; }
    /// <summary>true / false, or null when it cannot tell (bad arguments): the rule is then skipped.</summary>
    bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args);
}

/// <summary>Hit counter of one rule (since this node started).</summary>
public sealed class AclHit
{
    public long Hits;
    public DateTime LastUtc;
    [JsonIgnore] public object Lock { get; } = new();
}
