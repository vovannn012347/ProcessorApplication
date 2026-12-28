using Microsoft.AspNetCore.Mvc;

using ProcessorApplication.Infrastructure.Plugins;

namespace ProcessorApplication.ViewComponents;

/// <summary>Renders what loaded plugins contribute to a named slot (<see cref="PluginSlots"/>); nothing without plugins.</summary>
public class PluginSlotViewComponent : ViewComponent
{
    private readonly PluginRegistry? _plugins;
    public PluginSlotViewComponent(IServiceProvider services) => _plugins = services.GetService<PluginRegistry>();

    public IViewComponentResult Invoke(string slot)
    {
        var items = _plugins?.ForSlot(slot).Select(x => x.Item.ViewComponent).ToList() ?? new List<string>();
        if (items.Count == 0) return Content(string.Empty);
        return View(items);
    }
}
