using System.Globalization;

using Common.Interfaces.Access;

namespace P2PModule.Services.Access;

internal static class AclArgs
{
    public static string? Get(IReadOnlyDictionary<string, string> args, string name) =>
        args.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    public static IEnumerable<string> List(string? v) =>
        (v ?? string.Empty).Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Optional number: (ok, value). ok = false when present but not a number.</summary>
    public static (bool Ok, double? Value) Number(IReadOnlyDictionary<string, string> args, string name)
    {
        var s = Get(args, name);
        if (s == null) return (true, null);
        return double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (true, d) : (false, null);
    }
}

public sealed class AnyCondition : IAclCondition
{
    public string Kind => "any";
    public string DisplayName => "Any node";
    public IReadOnlyList<AclArgSpec> Args { get; } = Array.Empty<AclArgSpec>();
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args) => true;
}

public sealed class NodeIdCondition : IAclCondition
{
    public string Kind => "node";
    public string DisplayName => "Node is";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[] { new AclArgSpec("ids", "Node IDs", "text", "id1, id2") };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var ids = AclArgs.List(AclArgs.Get(args, "ids")).ToList();
        if (ids.Count == 0) return null;
        return ids.Any(i => i.Equals(facts.NodeId, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class TagCondition : IAclCondition
{
    public string Kind => "tag";
    public string DisplayName => "Node has tag";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[] { new AclArgSpec("tags", "Tags (any of)", "text", "whitelist, sus") };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var tags = AclArgs.List(AclArgs.Get(args, "tags")).ToList();
        if (tags.Count == 0) return null;
        return tags.Any(t => facts.Tags.Contains(t));
    }
}

public sealed class RatingCondition : IAclCondition
{
    public string Kind => "rating";
    public string DisplayName => "Rating between";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[]
    {
        new AclArgSpec("min", "From (≥)", "number", "-100"),
        new AclArgSpec("max", "Below (<)", "number", "100"),
    };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var (okMin, min) = AclArgs.Number(args, "min");
        var (okMax, max) = AclArgs.Number(args, "max");
        if (!okMin || !okMax || (min == null && max == null)) return null;
        return (min == null || facts.Rating >= min) && (max == null || facts.Rating < max);
    }
}

public sealed class CertaintyCondition : IAclCondition
{
    public string Kind => "certainty";
    public string DisplayName => "Certainty between";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[]
    {
        new AclArgSpec("min", "From (≥)", "number", "0"),
        new AclArgSpec("max", "Below (<)", "number", "1"),
    };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var (okMin, min) = AclArgs.Number(args, "min");
        var (okMax, max) = AclArgs.Number(args, "max");
        if (!okMin || !okMax || (min == null && max == null)) return null;
        return (min == null || facts.Certainty >= min) && (max == null || facts.Certainty < max);
    }
}

public sealed class DirectionCondition : IAclCondition
{
    public string Kind => "direction";
    public string DisplayName => "Direction is";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[] { new AclArgSpec("is", "Direction", "choice", null, new[] { "inbound", "outbound" }) };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var v = AclArgs.Get(args, "is");
        if (!Enum.TryParse<AccessDirection>(v, true, out var d) || d == AccessDirection.Any) return null;
        return facts.Direction == d;
    }
}

public sealed class PurposeCondition : IAclCondition
{
    public string Kind => "purpose";
    public string DisplayName => "Purpose is";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[]
    {
        new AclArgSpec("is", "Purposes (any of)", "text", "connect, keeplink, vote, relay, work"),
    };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var list = AclArgs.List(AclArgs.Get(args, "is")).ToList();
        if (list.Count == 0) return null;
        var parsed = new List<AccessPurpose>();
        foreach (var s in list)
        {
            if (!Enum.TryParse<AccessPurpose>(s, true, out var p)) return null;
            parsed.Add(p);
        }
        return parsed.Contains(facts.Purpose);
    }
}

public sealed class RoleCondition : IAclCondition
{
    public string Kind => "role";
    public string DisplayName => "Node announces role";
    public IReadOnlyList<AclArgSpec> Args { get; } = new[] { new AclArgSpec("roles", "Roles (any of)", "text", "tracker, file_node") };
    public bool? Matches(NodeFacts facts, IReadOnlyDictionary<string, string> args)
    {
        var roles = AclArgs.List(AclArgs.Get(args, "roles")).ToList();
        if (roles.Count == 0) return null;
        return roles.Any(r => facts.Roles.Contains(r, StringComparer.OrdinalIgnoreCase));
    }
}
