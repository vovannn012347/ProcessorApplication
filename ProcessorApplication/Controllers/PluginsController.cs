using Microsoft.AspNetCore.Mvc;

using ProcessorApplication.Attributes;
using ProcessorApplication.Infrastructure.Plugins;
using ProcessorApplication.Utils;

namespace ProcessorApplication.Controllers;

/// <summary>Admin page: every plugin found at startup, whether it loaded and why not. /Main/Plugins/Index</summary>
[AdminAccess]
[ModuleRoute("Main")]
[Route("/[area]/[controller]/[action]/{id?}")]
public class PluginsController : Controller
{
    private readonly PluginRegistry _plugins;
    public PluginsController(PluginRegistry plugins) => _plugins = plugins;

    [HttpGet]
    public IActionResult Index()
    {
        var model = _plugins.All.OrderBy(p => p.HostModule).ThenBy(p => p.Id).ToList();
        return Request.IsAjaxRequest() ? PartialView(model) : View(model);
    }
}
