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
    public SwarmMonitorController(SwarmCollector collector) => _collector = collector;

    [HttpGet]
    public IActionResult Index() => Request.IsAjaxRequest() ? PartialView() : View();

    [HttpGet]
    public async Task<IActionResult> Data(bool fresh = false) => Json(await _collector.GatherAsync(fresh));
}
