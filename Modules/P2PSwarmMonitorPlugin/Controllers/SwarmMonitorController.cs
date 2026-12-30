using Microsoft.AspNetCore.Mvc;

using P2PSwarmMonitorPlugin.Services;

using ProcessorApplication.Attributes;
using ProcessorApplication.Utils;

namespace P2PSwarmMonitorPlugin.Controllers;

/// <summary>/P2P/SwarmMonitor/Index: every reachable node's status on one page; Data: the same as JSON (polled by the page).</summary>
[AdminAccess("Admin,NetworkAdmin")]
[ModuleRoute("P2P")]
[Route("/[area]/[controller]/[action]/{id?}")]
public class SwarmMonitorController : Controller
{
    private readonly SwarmCollector _collector;
    private readonly ReportStore _store;
    public SwarmMonitorController(SwarmCollector collector, ReportStore store) { _collector = collector; _store = store; }

    [HttpGet]
    public IActionResult Index() => Request.IsAjaxRequest() ? PartialView() : View();

    [HttpGet]
    public async Task<IActionResult> Data(bool ask = false) => Json(await _collector.SnapshotAsync(ask));

    /// <summary>Collector only: how the others rated each node over the run (history-time buckets).</summary>
    [HttpGet]
    public IActionResult History(int bucketMinutes = 60) => Json(_store.History(bucketMinutes));
}
