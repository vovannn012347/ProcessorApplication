using System.Text.Json;

using Common.Infrastructure;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;

namespace P2PModule.Services.Access;

public interface IAclStore
{
    /// <summary>A copy of all lists (admin list first).</summary>
    AclDocument GetDocument();
    /// <summary>Replaces all lists. The admin list is kept (created if missing) and put first; ids are made unique.</summary>
    void SaveDocument(AclDocument document);

    IReadOnlySet<string> GetTags(string nodeId);
    /// <summary>Every node with at least one tag.</summary>
    IReadOnlyDictionary<string, IReadOnlySet<string>> GetAllTags();
    void SetTag(string nodeId, string tag, bool on);
    void ClearTags(string nodeId);

    /// <summary>Makes sure the admin list exists, is first and has the rule for this button tag (whitelist, blacklist, sus).</summary>
    void EnsureAdminRuleFor(string tag);

    event Action? Changed;
}

/// <summary>
/// Access lists and admin tags, as JSON files in &lt;DataStoragePath&gt;/access (acl.json, tags.json).
/// The admin list ("admin") is always first; a "default" list with today's behaviour is created on first start.
/// </summary>
public class AclStore : IAclStore
{
    public const string AdminListId = "admin";
    public const string DefaultListId = "default";
    public const string TagWhitelist = "whitelist";
    public const string TagBlacklist = "blacklist";
    public const string TagSuspicious = "sus";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly ILogger<AclStore> _logger;
    private readonly object _lock = new();
    private AclDocument? _doc;
    private Dictionary<string, HashSet<string>>? _tags;

    public event Action? Changed;

    public AclStore(IOptionsMonitor<P2PSettings> p2p, ILogger<AclStore> logger)
    {
        _p2p = p2p;
        _logger = logger;
    }

    private string Dir => Path.Combine(_p2p.CurrentValue.DataStoragePath ?? "./Module_Data/P2P", "access");
    private string AclFile => Path.Combine(Dir, "acl.json");
    private string TagFile => Path.Combine(Dir, "tags.json");

    // ---------------------------------------------------------------- lists

    public AclDocument GetDocument()
    {
        lock (_lock) return Clone(Load());
    }

    public void SaveDocument(AclDocument document)
    {
        lock (_lock)
        {
            var doc = Clone(document ?? new AclDocument());
            doc.OverridesMigrated = Load().OverridesMigrated;
            Normalize(doc);
            _doc = doc;
            Write(AclFile, _doc);
        }
        Changed?.Invoke();
    }

    public void EnsureAdminRuleFor(string tag)
    {
        bool changed;
        lock (_lock)
        {
            var doc = Load();
            var admin = doc.Lists.First(l => l.Id == AdminListId);
            changed = false;
            if (!admin.Rules.Any(r => r.Match.Any(c => c.Kind == "tag" && AclArgs.List(c.Args.GetValueOrDefault("tags")).Contains(tag, StringComparer.OrdinalIgnoreCase))))
            {
                var rule = AdminRule(tag);
                if (rule != null)
                {
                    rule.Seq = admin.Rules.Count == 0 ? 10 : admin.Rules.Max(r => r.Seq) + 10;
                    admin.Rules.Add(rule);
                    changed = true;
                }
            }
            if (!admin.Enabled) { admin.Enabled = true; changed = true; }
            if (changed) Write(AclFile, doc);
        }
        if (changed) Changed?.Invoke();
    }

    private static AclRule? AdminRule(string tag) => tag.ToLowerInvariant() switch
    {
        TagWhitelist => new AclRule
        {
            Comment = "Whitelist button: always in, everything allowed",
            Match = { Cond("tag", ("tags", TagWhitelist)) },
            Interactions = AclRule.All(AclRule.Allow),
        },
        TagBlacklist => new AclRule
        {
            Comment = "Blacklist button: refused, links closed",
            Match = { Cond("tag", ("tags", TagBlacklist)) },
            Interactions = AclRule.All(AclRule.Deny),
        },
        TagSuspicious => new AclRule
        {
            Comment = "Suspicious button: probation at double price, no vote, no work",
            Match = { Cond("tag", ("tags", TagSuspicious)) },
            Interactions = Probationary(),
            ActionArgs = new(StringComparer.OrdinalIgnoreCase) { ["attemptsPer10"] = "10", ["floor"] = "10" },
        },
        _ => null,
    };

    /// <summary>Connect on probation; once in, the link stays and its bundles are passed on; no vote, no work.</summary>
    internal static Dictionary<string, string> Probationary() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["connect"] = AclRule.Probation, ["keeplink"] = AclRule.Allow, ["vote"] = AclRule.Deny, ["relay"] = AclRule.Allow, ["work"] = AclRule.Deny,
    };

    private static AclCondition Cond(string kind, params (string Key, string Value)[] args)
    {
        var c = new AclCondition { Kind = kind };
        foreach (var (k, v) in args) c.Args[k] = v;
        return c;
    }

    private AclDocument Load()
    {
        if (_doc != null) return _doc;
        AclDocument? doc = null;
        try
        {
            if (File.Exists(AclFile)) doc = JsonSerializer.Deserialize<AclDocument>(File.ReadAllText(AclFile));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Access] Could not read {File}; starting from the default lists (the file is kept as .bad).", AclFile);
            try { File.Copy(AclFile, AclFile + ".bad", overwrite: true); } catch { }
        }

        bool fresh = doc == null;
        bool oldFormat = doc != null && doc.Lists.Any(l => l.Rules != null && l.Rules.Any(r => r.Action != null));
        doc ??= new AclDocument();
        if (fresh)
        {
            doc.Lists.Add(new AclList
            {
                Id = DefaultListId,
                Name = "Default (by rating)",
                Rules =
                {
                    new AclRule { Seq = 10, Comment = "Known or new nodes at 0 or above: everything allowed", Match = { Cond("rating", ("min", "0")) }, Interactions = AclRule.All(AclRule.Allow) },
                    new AclRule { Seq = 20, Comment = "Below 0: probation (time investment to connect), no vote, no work", Match = { Cond("any") }, Interactions = Probationary() },
                },
            });
        }
        Normalize(doc);
        _doc = doc;
        if (!doc.OverridesMigrated) MigrateOldOverrides(doc);
        if (fresh || oldFormat || !File.Exists(AclFile)) Write(AclFile, doc);
        return doc;
    }

    /// <summary>Admin list exists, first, with its three button rules when new; ids unique; rules sorted by number.</summary>
    private static void Normalize(AclDocument doc)
    {
        doc.Lists ??= new List<AclList>();
        var admin = doc.Lists.FirstOrDefault(l => l.Id == AdminListId);
        if (admin == null)
        {
            admin = new AclList { Id = AdminListId, Name = "Admin overrides" };
            int seq = 10;
            foreach (var tag in new[] { TagWhitelist, TagBlacklist, TagSuspicious })
            {
                var r = AdminRule(tag)!;
                r.Seq = seq;
                seq += 10;
                admin.Rules.Add(r);
            }
        }
        doc.Lists.Remove(admin);
        doc.Lists.Insert(0, admin);
        if (string.IsNullOrWhiteSpace(admin.Name)) admin.Name = "Admin overrides";

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int n = 1;
        foreach (var list in doc.Lists)
        {
            list.Rules ??= new List<AclRule>();
            if (string.IsNullOrWhiteSpace(list.Id) || !ids.Add(list.Id))
            {
                string id;
                do id = $"list{n++}"; while (!ids.Add(id));
                list.Id = id;
            }
            if (string.IsNullOrWhiteSpace(list.Name)) list.Name = list.Id;
            foreach (var r in list.Rules)
            {
                r.Match ??= new List<AclCondition>();
                r.ActionArgs = new Dictionary<string, string>(r.ActionArgs ?? new(), StringComparer.OrdinalIgnoreCase);
                r.Interactions = (r.Interactions ?? new()).GroupBy(kv => kv.Key.Trim().ToLowerInvariant())
                    .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);
                if (r.Action != null) MigrateActionRights(r);
                foreach (var key in r.Interactions.Keys.ToList())
                {
                    string v = (r.Interactions[key] ?? string.Empty).Trim().ToLowerInvariant();
                    if (v == AclRule.Pass || v.Length == 0) r.Interactions.Remove(key); else r.Interactions[key] = v;
                }
            }
            list.Rules = list.Rules.OrderBy(r => r.Seq).ToList();
        }
    }

    /// <summary>One action + rights (format of 27.12) → per-interaction values.</summary>
    private static void MigrateActionRights(AclRule r)
    {
        var rights = new HashSet<string>(r.Rights ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        string action = r.Action!.Trim().ToLowerInvariant();
        string Right(string name) => rights.Contains(name) ? AclRule.Allow : AclRule.Deny;
        if (r.Interactions.Count == 0)
        {
            r.Interactions = action switch
            {
                "deny" => AclRule.All(AclRule.Deny),
                "probation" => new(StringComparer.OrdinalIgnoreCase)
                {
                    ["connect"] = AclRule.Probation, ["keeplink"] = AclRule.Allow, ["vote"] = AclRule.Deny,
                    ["relay"] = Right("relay"), ["work"] = Right("work"),
                },
                "permit" => new(StringComparer.OrdinalIgnoreCase)
                {
                    ["connect"] = AclRule.Allow, ["keeplink"] = AclRule.Allow,
                    ["vote"] = Right("vote"), ["relay"] = Right("relay"), ["work"] = Right("work"),
                },
                _ => new(StringComparer.OrdinalIgnoreCase) { ["connect"] = action },   // a plugin action: kept, the rule is skipped while it is missing
            };
        }
        r.Action = null;
        r.Rights = null;
    }

    // ---------------------------------------------------------------- tags

    public IReadOnlySet<string> GetTags(string nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return new HashSet<string>();
        lock (_lock)
        {
            return LoadTags().TryGetValue(nodeId, out var set)
                ? new HashSet<string>(set, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public IReadOnlyDictionary<string, IReadOnlySet<string>> GetAllTags()
    {
        lock (_lock)
        {
            return LoadTags().Where(kv => kv.Value.Count > 0)
                .ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)new HashSet<string>(kv.Value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SetTag(string nodeId, string tag, bool on)
    {
        tag = (tag ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(tag) || tag.Any(char.IsWhiteSpace) || tag.Contains(',')) return;
        lock (_lock)
        {
            var tags = LoadTags();
            if (!tags.TryGetValue(nodeId, out var set)) tags[nodeId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool changed = on ? set.Add(tag) : set.Remove(tag);
            if (set.Count == 0) tags.Remove(nodeId);
            if (!changed) return;
            Write(TagFile, tags);
        }
        _logger.LogWarning("[Access] Admin {Action} tag '{Tag}' {Prep} node {NodeId}.", on ? "set" : "removed", tag, on ? "on" : "from", nodeId);
        Changed?.Invoke();
    }

    public void ClearTags(string nodeId)
    {
        lock (_lock)
        {
            if (!LoadTags().Remove(nodeId)) return;
            Write(TagFile, _tags!);
        }
        _logger.LogWarning("[Access] Admin cleared all tags of node {NodeId}.", nodeId);
        Changed?.Invoke();
    }

    private Dictionary<string, HashSet<string>> LoadTags()
    {
        if (_tags != null) return _tags;
        _tags = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(TagFile))
            {
                var raw = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(TagFile));
                foreach (var (node, list) in raw ?? new())
                    _tags[node] = new HashSet<string>(list ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "[Access] Could not read {File}.", TagFile); }
        return _tags;
    }

    // ---------------------------------------------------------------- migration, files

    private sealed class OldOverride
    {
        public string NodeId { get; set; } = string.Empty;
        public bool ForceWhitelist { get; set; }
        public bool ForceBlacklist { get; set; }
        public int? OverrideTrustScore { get; set; }
    }

    /// <summary>The old whitelist/blacklist overrides become tags; a forced rating is no longer supported (logged once).</summary>
    private void MigrateOldOverrides(AclDocument doc)
    {
        doc.OverridesMigrated = true;
        string oldFile = Path.Combine(NodeHome.Folder, "data", "p2p", "overrides.json");
        try
        {
            if (!File.Exists(oldFile)) { Write(AclFile, doc); return; }
            var old = JsonSerializer.Deserialize<List<OldOverride>>(File.ReadAllText(oldFile)) ?? new();
            var tags = LoadTags();
            foreach (var o in old.Where(o => !string.IsNullOrEmpty(o.NodeId)))
            {
                string? tag = o.ForceBlacklist ? TagBlacklist : o.ForceWhitelist ? TagWhitelist : null;
                if (tag != null)
                {
                    if (!tags.TryGetValue(o.NodeId, out var set)) tags[o.NodeId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(tag);
                }
                else if (o.OverrideTrustScore.HasValue)
                {
                    _logger.LogWarning("[Access] Old override 'rating {Score}' for {NodeId} is not carried over: admins now set what to do with a node (tags, rules), not its rating.",
                        o.OverrideTrustScore, o.NodeId);
                }
            }
            Write(TagFile, tags);
            Write(AclFile, doc);
            File.Move(oldFile, oldFile + ".migrated", overwrite: true);
            _logger.LogInformation("[Access] {Count} old admin override(s) turned into tags.", old.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Access] Could not migrate old overrides from {File}.", oldFile);
        }
    }

    private void Write<T>(string file, T value)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex) { _logger.LogError(ex, "[Access] Could not write {File}.", file); }
    }

    private static AclDocument Clone(AclDocument doc) =>
        JsonSerializer.Deserialize<AclDocument>(JsonSerializer.Serialize(doc))!;
}
