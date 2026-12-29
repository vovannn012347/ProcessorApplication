using Common.Interfaces.Menu;

using Microsoft.AspNetCore.Mvc.ApplicationParts;

namespace ProcessorApplication.Infrastructure.Plugins;

/// <summary>
/// The one place that runs a module's lifecycle: every call goes to the module first, then to each of its loaded
/// plugins (built into the module or from their own folder), in load order. A plugin's injection runs right after its
/// module's, so it can replace the module's registrations; a failing plugin hook marks that plugin Failed and the
/// module and the other plugins go on. Adding a lifecycle point to IModule means adding it here once.
/// </summary>
public class ModuleLifecycle
{
    private readonly PluginRegistry _plugins;
    public ModuleLifecycle(PluginRegistry plugins) => _plugins = plugins;

    public PluginRegistry Plugins => _plugins;

    private IEnumerable<PluginInfo> For(IModule m) => _plugins.ForModule(m.ModuleId).ToList();

    public IEnumerable<string> ListAdvertisedCapabilities(IModule m)
    {
        var all = (m.ListAdvertisedCapabilities() ?? Array.Empty<string>()).ToList();
        foreach (var p in For(m)) PluginLoader.Run(p, "ListAdvertisedCapabilities", () => all.AddRange(p.Instance!.ListAdvertisedCapabilities() ?? Array.Empty<string>()));
        return all;
    }

    public void ConfigureServices(IModule m, IServiceCollection services, IConfiguration config, IMvcBuilder mvc)
    {
        m.ConfigureServices(services, config.GetSection(m.ModuleId));
        foreach (var p in For(m))
        {
            PluginLoader.Run(p, "ConfigureServices", () =>
            {
                if (!p.BuiltIn)
                {
                    mvc.AddApplicationPart(p.Assembly!);
                    if (p.ViewsAssembly != null)
                        mvc.ConfigureApplicationPartManager(apm => apm.ApplicationParts.Add(new CompiledRazorAssemblyPart(p.ViewsAssembly)));
                }
                p.Instance!.ConfigureServices(services, config.GetSection(PluginLoader.SectionKey(m.ModuleId, p.Id)), config.GetSection(m.ModuleId));
            });
        }
    }

    public void PrestartInit(IModule m, IHost host)
    {
        m.PrestartInit(host);
        foreach (var p in For(m)) PluginLoader.Run(p, "PrestartInit", () => p.Instance!.PrestartInit(host));
    }

    public void Configure(IModule m, IApplicationBuilder app, IWebHostEnvironment env)
    {
        m.Configure(app, env);
        foreach (var p in For(m)) PluginLoader.Run(p, "Configure", () => p.Instance!.Configure(app, env));
    }

    public void ConfigureEndpoints(IModule m, IEndpointRouteBuilder endpoints)
    {
        m.ConfigureEndpoints(endpoints);
        foreach (var p in For(m)) PluginLoader.Run(p, "ConfigureEndpoints", () => p.Instance!.ConfigureEndpoints(endpoints));
    }

    public List<MenuItemViewModel> GetMenuItems(IModule m, IServiceProvider services)
    {
        var items = m.GetMenuItems(services)?.ToList() ?? new List<MenuItemViewModel>();
        foreach (var p in For(m))
        {
            try { items.AddRange(p.Instance!.GetMenuItems(services) ?? Array.Empty<MenuItemViewModel>()); }
            catch (Exception ex) { Console.WriteLine($"[Plugins] {p.Id}: GetMenuItems failed: {ex.Message}"); }
        }
        return items;
    }

    public IEnumerable<string> GetDefinedRoles(IModule m)
    {
        var roles = (m.GetDefinedRoles() ?? Array.Empty<string>()).ToList();
        foreach (var p in For(m))
        {
            try { roles.AddRange(p.Instance!.GetDefinedRoles() ?? Array.Empty<string>()); }
            catch (Exception ex) { Console.WriteLine($"[Plugins] {p.Id}: GetDefinedRoles failed: {ex.Message}"); }
        }
        return roles.Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
