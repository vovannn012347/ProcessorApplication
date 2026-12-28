using Common.Interfaces.Menu;

using Microsoft.AspNetCore.Identity;

using ProcessorApplication.Infrastructure;

namespace ProcessorApplication.Services;

public class ModuleService : IModuleService
{

    private readonly IEnumerable<IModule> _modules;
    private readonly ProcessorApplication.Infrastructure.Plugins.PluginRegistry? _plugins;

    public ModuleService(
        IEnumerable<IModule> modules, IServiceProvider services)
    {
        _modules = modules;
        _plugins = services.GetService<ProcessorApplication.Infrastructure.Plugins.PluginRegistry>();
    }

    // Gets the list of modules for the TOP NAVBAR
    public IEnumerable<ModuleInfoViewModel> GetModuleInfo()
    {
        return _modules.Select(m => new ModuleInfoViewModel
        {
            ModuleId = m.ModuleId,
            Name = m.Name,
            Roles = m.GetRequiredRoles().ToArray()
        });
    }

    // Gets the sidebar menu for a specific module
    public List<MenuItemViewModel> GetMenuItems(string moduleId, IServiceProvider services)
    {
        var module = _modules.FirstOrDefault(m => string.Equals(m.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase));
        // Pass the container down to the module
        var items = module?.GetMenuItems(services)?.ToList() ?? new ();
        if (module != null && _plugins != null)
        {
            foreach (var p in _plugins.ForModule(module.ModuleId))
            {
                try { items.AddRange(p.Instance!.GetMenuItems(services) ?? Array.Empty<MenuItemViewModel>()); }
                catch (Exception ex) { Console.WriteLine($"[Plugins] {p.Id}: GetMenuItems failed: {ex.Message}"); }
            }
        }
        return items;
    }
}