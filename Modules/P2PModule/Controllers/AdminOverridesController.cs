using Common.Interfaces.Access;

using Microsoft.AspNetCore.Mvc;

using P2PModule.Interfaces;
using P2PModule.Services.Access;
using P2PModule.Services.Connection;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

using ProcessorApplication.Attributes;

namespace P2PModule.Controllers;

public class AdminNodeRow
{
    public string NodeId { get; set; } = string.Empty;
    public double Rating { get; set; }
    public double Certainty { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool Connected { get; set; }
    public string Decision { get; set; } = string.Empty;
    public string DecisionClass { get; set; } = string.Empty;
    public string DecisionReason { get; set; } = string.Empty;
}

/// <summary>
/// Admin overrides: big buttons per node that set tags (whitelist, blacklist, suspicious, own tags). The tags are matched
/// by the admin access list, which is always evaluated first; the buttons create its rules when they are missing.
/// </summary>
[ModuleRoute("P2P")]
[Route("/[area]/[controller]/[action]/{id?}")]
[AdminAccess("NetworkAdmin")]
[ApiExplorerSettings(IgnoreApi = true)]
public class AdminOverridesController : Controller
{
    private readonly IAclStore _store;
    private readonly IAccessPolicy _policy;
    private readonly IRatingService _rating;
    private readonly IPeerTracker _peerTracker;
    private readonly IPeerConnectionManager _connections;
    private readonly IConsensusStore _consensusStore;

    public AdminOverridesController(IAclStore store, IAccessPolicy policy, IRatingService rating, IPeerTracker peerTracker,
        IPeerConnectionManager connections, IConsensusStore consensusStore)
    {
        _store = store;
        _policy = policy;
        _rating = rating;
        _peerTracker = peerTracker;
        _connections = connections;
        _consensusStore = consensusStore;
    }

    [HttpGet]
    public IActionResult Index()
    {
        var tags = _store.GetAllTags();
        var connected = new HashSet<string>(_connections.GetActiveConnections().Where(c => c?.NodeId != null).Select(c => c.NodeId), StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _peerTracker.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
            if (!string.IsNullOrEmpty(p?.Identity?.NodeId)) ids.Add(p.Identity.NodeId);
        foreach (var id in tags.Keys) ids.Add(id);

        var rows = ids.Select(id =>
        {
            var o = _rating.GetOpinion(id);
            var d = _policy.Decide(id, AccessPurpose.Connect, AccessDirection.Inbound);
            return new AdminNodeRow
            {
                NodeId = id,
                Rating = Math.Round(o.Rating, 1),
                Certainty = Math.Round(o.Certainty, 2),
                Tags = tags.TryGetValue(id, out var t) ? t.OrderBy(x => x).ToList() : new List<string>(),
                Connected = connected.Contains(id),
                Decision = d.Action switch { AccessAction.Permit => "in", AccessAction.Deny => "refused", _ => "probation" },
                DecisionClass = d.Action switch { AccessAction.Permit => "ok", AccessAction.Deny => "bad", _ => "warn" },
                DecisionReason = d.Reason,
            };
        })
        .OrderByDescending(r => r.Tags.Count > 0).ThenBy(r => r.Rating).ThenBy(r => r.NodeId)
        .ToList();
        return View(rows);
    }

    /// <summary>The big buttons. whitelist / blacklist / sus toggle their tag (whitelist and blacklist exclude each other); clear removes all tags.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Button(string nodeId, string kind)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return Json(new { success = false, message = "No node given." });
        nodeId = nodeId.Trim();
        var tags = _store.GetTags(nodeId);
        switch ((kind ?? string.Empty).ToLowerInvariant())
        {
            case AclStore.TagWhitelist:
                _store.EnsureAdminRuleFor(AclStore.TagWhitelist);
                bool wl = !tags.Contains(AclStore.TagWhitelist);
                _store.SetTag(nodeId, AclStore.TagWhitelist, wl);
                if (wl) { _store.SetTag(nodeId, AclStore.TagBlacklist, false); _store.SetTag(nodeId, AclStore.TagSuspicious, false); }
                break;
            case AclStore.TagBlacklist:
                _store.EnsureAdminRuleFor(AclStore.TagBlacklist);
                bool bl = !tags.Contains(AclStore.TagBlacklist);
                _store.SetTag(nodeId, AclStore.TagBlacklist, bl);
                if (bl)
                {
                    _store.SetTag(nodeId, AclStore.TagWhitelist, false);
                    await _connections.KillConnectionAsync(nodeId, "Blacklisted by the administrator.");
                }
                break;
            case AclStore.TagSuspicious:
                _store.EnsureAdminRuleFor(AclStore.TagSuspicious);
                _store.SetTag(nodeId, AclStore.TagSuspicious, !tags.Contains(AclStore.TagSuspicious));
                break;
            case "clear":
                _store.ClearTags(nodeId);
                break;
            default:
                return Json(new { success = false, message = "Unknown button." });
        }
        return Json(new { success = true });
    }

    /// <summary>Own tags, for use in fine-grained access lists.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Tag(string nodeId, string tag, bool on)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || string.IsNullOrWhiteSpace(tag)) return Json(new { success = false, message = "Node and tag are needed." });
        tag = tag.Trim().ToLowerInvariant();
        if (tag.Any(char.IsWhiteSpace) || tag.Contains(','))
            return Json(new { success = false, message = "A tag is one word (letters, digits, - or _)." });
        _store.SetTag(nodeId.Trim(), tag, on);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Sever(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return Json(new { success = false, message = "No node given." });
        bool done = await _connections.KillConnectionAsync(nodeId, "Cut by the administrator.");
        return Json(new { success = done, message = done ? "Connection cut." : "There is no live connection to this node." });
    }

    /// <summary>Forgets the node: live connection, memory and every day of history.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Wipe(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return Json(new { success = false, message = "No node given." });
        try
        {
            if (_peerTracker.GetPeer(nodeId, historic: false) != null)
                await _connections.KillConnectionAsync(nodeId, "Forgotten by the administrator.");
            foreach (string day in _peerTracker.GetPeerIndex(nodeId)?.IndexEpochs.ToList() ?? new List<string>())
            {
                var dayPeers = _consensusStore.GetHistoricalPeers(day);
                if (dayPeers != null && dayPeers.Contains(nodeId)) _consensusStore.UpdateHistoricalPeer(day, nodeId, null!);
            }
            _peerTracker.RemovePeer(nodeId);
            await _peerTracker.FlushPendingUpdatesToDiskAsync();
            return Json(new { success = true, message = $"Node {nodeId} forgotten (memory and history). Its tags are kept." });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = $"Could not forget the node: {ex.Message}" });
        }
    }
}
