using Common.Interfaces.Access;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Services.Access;

using ProcessorApplication.Attributes;

namespace P2PModule.Controllers;

/// <summary>
/// Fine-grained access rules: the lists (reorder, rename, create, delete, switch on/off; the admin list stays first)
/// and the rules of each list. The editor runs in the page; this controller hands it the lists, the hit counters and
/// the available conditions, saves the whole set, and explains which rule would decide for a node.
/// </summary>
[ModuleRoute("P2P")]
[Route("/[area]/[controller]/[action]/{id?}")]
[AdminAccess("NetworkAdmin")]
[ApiExplorerSettings(IgnoreApi = true)]
public class AccessRulesController : Controller
{
    private readonly IAclStore _store;
    private readonly IAclEvaluator _evaluator;
    private readonly IOptionsMonitor<RatingSettings> _settings;

    public AccessRulesController(IAclStore store, IAclEvaluator evaluator, IOptionsMonitor<RatingSettings> settings)
    {
        _store = store;
        _evaluator = evaluator;
        _settings = settings;
    }

    [HttpGet]
    public IActionResult Index() => View();

    [HttpGet]
    public IActionResult Data()
    {
        var cfg = _settings.CurrentValue;
        var tags = _store.GetAllTags().Values.SelectMany(t => t)
            .Concat(new[] { AclStore.TagWhitelist, AclStore.TagBlacklist, AclStore.TagSuspicious })
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t).ToList();
        return Json(new
        {
            document = _store.GetDocument(),
            adminListId = AclStore.AdminListId,
            hits = _evaluator.Hits.ToDictionary(kv => kv.Key, kv => new { hits = kv.Value.Hits, lastUtc = kv.Value.LastUtc }),
            conditions = _evaluator.Conditions.OrderBy(c => c.DisplayName).Select(c => new
            {
                kind = c.Kind,
                displayName = c.DisplayName,
                args = c.Args.Select(a => new { name = a.Name, label = a.Label, type = a.Type, placeholder = a.Placeholder, choices = a.Choices }),
            }),
            values = _evaluator.Actions,
            interactions = new[]
            {
                new { key = "connect", label = "Connect", help = "It opens a connection to us (probation possible)" },
                new { key = "keeplink", label = "Keep link", help = "An existing link stays; we may dial it for our work" },
                new { key = "vote", label = "Vote", help = "Its say in consensus decisions" },
                new { key = "relay", label = "Relay", help = "We pass its trust bundles and gossip on" },
                new { key = "work", label = "Work", help = "Jobs and files with us (file transfer, processing)" },
            },
            tags,
            probationDefaults = new { attemptsPer10 = cfg.ProbationAttemptsPer10, minIntervalSeconds = cfg.ProbationMinIntervalSeconds, resetMinutes = cfg.ProbationResetMinutes },
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Save([FromBody] AclDocument document)
    {
        if (document?.Lists == null) return Json(new { success = false, message = "Nothing to save." });
        foreach (var list in document.Lists)
        {
            var dup = list.Rules?.GroupBy(r => r.Seq).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) return Json(new { success = false, message = $"List '{list.Name}': rule number {dup.Key} is used twice." });
        }
        _store.SaveDocument(document);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Test(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return Json(new { success = false, message = "Type a node ID." });
        nodeId = nodeId.Trim();
        var cases = new[]
        {
            (AccessPurpose.Connect, AccessDirection.Inbound),
            (AccessPurpose.KeepLink, AccessDirection.Any),
            (AccessPurpose.Vote, AccessDirection.Any),
            (AccessPurpose.Relay, AccessDirection.Any),
            (AccessPurpose.Work, AccessDirection.Any),
        };
        NodeFacts? facts = null;
        var results = cases.Select(c =>
        {
            var (decision, f, trace) = _evaluator.Explain(nodeId, c.Item1, c.Item2);
            facts = f;
            return new
            {
                purpose = c.Item1.ToString(),
                allowed = decision.Allows(c.Item1),
                action = decision.Action.ToString(),
                rights = decision.Rights.ToString(),
                reason = decision.Reason,
                trace = trace.Select(t => new { list = t.List, seq = t.Seq, outcome = t.Outcome }),
            };
        }).ToList();
        return Json(new
        {
            success = true,
            facts = facts == null ? null : new { rating = Math.Round(facts.Rating, 1), certainty = Math.Round(facts.Certainty, 2), tags = facts.Tags, roles = facts.Roles },
            results,
        });
    }
}
