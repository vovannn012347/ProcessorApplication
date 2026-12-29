using Common.Interfaces.Menu;
using Common.Models;

namespace ProcessorApplication.Infrastructure.Plugins;

/// <summary>
/// An extension of one module (its host). Lives in its own folder under Modules (Modules/&lt;Folder&gt;/plugin.json, or
/// Modules/&lt;Module&gt;/Plugins/&lt;Folder&gt;/plugin.json) with its DLL. It is off unless enabled in settings:
/// &lt;HostModuleId&gt;:Plugins:&lt;PluginId&gt;:Enabled = true (global appsettings, the module's settings files or the
/// module's stored settings). Optional &lt;HostModuleId&gt;:Plugins:&lt;PluginId&gt;:Sha256 pins the DLL: a different file
/// is refused. A plugin runs with the application's full rights: it is not a sandbox.
/// <para>Every hook runs right after the same hook of its host module, so services a plugin registers replace the
/// module's own registrations of the same service.</para>
/// </summary>
public interface IModulePlugin
{
    /// <summary>Same as "Id" in plugin.json.</summary>
    string PluginId { get; }
    string Name { get; }
    Version Version { get; }

    /// <summary>
    /// The module this plugin extends (its parent), with the host versions it works with - like IModule.Dependencies.
    /// MinVersion: lowest host version (inclusive). MaxVersion: highest host version it was made for, compared only on
    /// the parts given (1.0 = any 1.0.x.x). A host outside the range refuses the plugin unless
    /// &lt;HostModuleId&gt;:Plugins:&lt;PluginId&gt;:ForceLoad = true (for a host that was updated while the plugin still works).
    /// Must match plugin.json's HostModule; plugin.json's MinHostVersion / MaxHostVersion, when given, take precedence.
    /// </summary>
    ModuleDependency Host { get; }

    /// <param name="pluginConfig">&lt;HostModuleId&gt;:Plugins:&lt;PluginId&gt; (the plugin's own settings)</param>
    /// <param name="moduleConfig">the host module's settings section</param>
    void ConfigureServices(IServiceCollection services, IConfiguration pluginConfig, IConfiguration moduleConfig);

    void PrestartInit(IHost host) { }
    void Configure(IApplicationBuilder app, IWebHostEnvironment env) { }
    void ConfigureEndpoints(IEndpointRouteBuilder endpoints) { }

    /// <summary>Added to the host module's side menu.</summary>
    IEnumerable<MenuItemViewModel> GetMenuItems(IServiceProvider services) => Array.Empty<MenuItemViewModel>();

    /// <summary>View components shown in named places of the pages (see <see cref="PluginSlots"/>).</summary>
    IEnumerable<PluginSlotContribution> GetUiContributions() => Array.Empty<PluginSlotContribution>();

    /// <summary>Roles the plugin adds (created like the module's own).</summary>
    IEnumerable<string> GetDefinedRoles() => Array.Empty<string>();
    /// <summary>Capabilities the plugin adds to what the node advertises.</summary>
    IEnumerable<string> ListAdvertisedCapabilities() => Array.Empty<string>();
    /// <summary>For a plugin built into its module (no plugin.json): the only environments it may run in; empty = any.</summary>
    IEnumerable<string> Environments => Array.Empty<string>();
}

/// <summary>A view component (by name, from the plugin's assembly) rendered in a named slot; lower Order first.</summary>
public record PluginSlotContribution(string Slot, string ViewComponent, int Order = 0);

/// <summary>Named places on the pages where plugins can add content.</summary>
public static class PluginSlots
{
    /// <summary>Every page, above the page content (banners, status lines).</summary>
    public const string LayoutTop = "layout.top";
}

/// <summary>plugin.json next to the plugin DLL.</summary>
public class PluginManifest
{
    public string Id { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Version { get; set; }
    /// <summary>ModuleId of the module it extends (its parent); must match the plugin's IModulePlugin.Host.</summary>
    public string HostModule { get; set; } = string.Empty;
    /// <summary>Lowest host version (inclusive); default: the plugin's Host.MinVersion.</summary>
    public string? MinHostVersion { get; set; }
    /// <summary>Highest host version, compared on the parts given ("1.0" = any 1.0.x.x); default: the plugin's Host.MaxVersion.</summary>
    public string? MaxHostVersion { get; set; }
    /// <summary>Only in these environments (ASPNETCORE_ENVIRONMENT); empty = everywhere.</summary>
    public List<string> Environments { get; set; } = new();
    /// <summary>DLL file name; default: the folder's name + .dll, else the only DLL with a plugin in it.</summary>
    public string? Assembly { get; set; }
}
