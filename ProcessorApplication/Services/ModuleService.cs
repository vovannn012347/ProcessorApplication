using Common.Interfaces.Menu;

using Microsoft.AspNetCore.Identity;

using ProcessorApplication.Infrastructure;

namespace ProcessorApplication.Services;

public class ModuleService : IModuleService
{

    private readonly IEnumerable<IModule> _modules;
    private readonly ProcessorApplication.Infrastructure.Plugins.ModuleLifecycle? _lifecycle;

    public ModuleService(
        IEnumerable<IModule> modules, IServiceProvider services)
    {
        _modules = modules;
        _lifecycle = services.GetService<ProcessorApplication.Infrastructure.Plugins.ModuleLifecycle>();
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
        if (module == null) return new();
        return _lifecycle != null ? _lifecycle.GetMenuItems(module, services) : module.GetMenuItems(services)?.ToList() ?? new();
    }
}