using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace ProcessorApplication.Infrastructure.Plugins;

public enum PluginState { Loaded, Disabled, Refused, Failed }

/// <summary>One plugin found on disk and what became of it (for the startup log and the Plugins page).</summary>
public class PluginInfo
{
    public string Id { get; init; } = string.Empty;
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string HostModule { get; init; } = string.Empty;
    public string Folder { get; init; } = string.Empty;
    /// <summary>Compiled into its module (IModule.GetBuiltInPlugins), no plugin.json.</summary>
    public bool BuiltIn { get; init; }
    public string? DllPath { get; set; }
    public string? Sha256 { get; set; }
    public bool PinnedHash { get; set; }
    /// <summary>Host versions the plugin works with, as shown (e.g. "P2P 1.0.0.0..1.0").</summary>
    public string? HostRange { get; set; }
    public string? HostVersion { get; set; }
    /// <summary>Loaded although the host version is outside the plugin's range (ForceLoad).</summary>
    public bool Forced { get; set; }
    public PluginState State { get; set; }
    public string Reason { get; set; } = string.Empty;
    public List<string> Environments { get; init; } = new();
    public IModulePlugin? Instance { get; set; }
    public Assembly? Assembly { get; set; }
    public Assembly? ViewsAssembly { get; set; }
    public List<string> Slots { get; } = new();
}

/// <summary>All plugins found at startup (loaded or not). Registered as a singleton.</summary>
public class PluginRegistry
{
    public IReadOnlyList<PluginInfo> All { get; }
    public PluginRegistry(IReadOnlyList<PluginInfo> all) => All = all;

    public IEnumerable<PluginInfo> Loaded => All.Where(p => p.State == PluginState.Loaded && p.Instance != null);

    public IEnumerable<PluginInfo> ForModule(string moduleId) =>
        Loaded.Where(p => string.Equals(p.HostModule, moduleId, StringComparison.OrdinalIgnoreCase));

    public IEnumerable<(PluginInfo Plugin, PluginSlotContribution Item)> ForSlot(string slot) =>
        Loaded.SelectMany(p => SafeContributions(p).Where(c => string.Equals(c.Slot, slot, StringComparison.OrdinalIgnoreCase)).Select(c => (p, c)))
              .OrderBy(x => x.c.Order);

    internal static IEnumerable<PluginSlotContribution> SafeContributions(PluginInfo p)
    {
        try { return p.Instance!.GetUiContributions()?.ToList() ?? new List<PluginSlotContribution>(); }
        catch (Exception ex) { Console.WriteLine($"[Plugins] {p.Id}: GetUiContributions failed: {ex.Message}"); return new List<PluginSlotContribution>(); }
    }
}

public static class PluginLoader
{
    public const string ManifestFile = "plugin.json";

    /// <summary>Settings key of a plugin: &lt;HostModuleId&gt;:Plugins:&lt;PluginId&gt;.</summary>
    public static string SectionKey(string hostModule, string pluginId) => $"{hostModule}:Plugins:{pluginId}";

    /// <summary>
    /// Finds plugin.json files in Modules/*/ and Modules/*/Plugins/*/ and loads the plugins that are enabled in settings,
    /// meant for this environment, whose host module is loaded (in a new enough version) and whose DLL matches the
    /// pinned hash (if one is set). Call after the modules' configuration sources are added (their stored settings
    /// can enable plugins too).
    /// </summary>
    public static PluginRegistry Load(IEnumerable<IModule> modules, IConfiguration config, string environmentName, string basePath)
    {
        var result = new List<PluginInfo>();
        var modulesPath = Path.Combine(basePath, "Modules");
        var byId = modules.ToDictionary(m => m.ModuleId, StringComparer.OrdinalIgnoreCase);

        // Plugins built into the modules: same rules, minus the manifest and the DLL
        foreach (var module in byId.Values)
        {
            IEnumerable<IModulePlugin> builtIn;
            try { builtIn = module.GetBuiltInPlugins()?.ToList() ?? new List<IModulePlugin>(); }
            catch (Exception ex) { Console.WriteLine($"[Plugins] {module.ModuleId}: GetBuiltInPlugins failed: {ex.Message}"); continue; }
            foreach (var instance in builtIn)
            {
                var info = new PluginInfo
                {
                    Id = instance.PluginId, Name = instance.Name, Version = instance.Version?.ToString(), HostModule = module.ModuleId,
                    Folder = $"(built into {module.ModuleId})", BuiltIn = true, Environments = instance.Environments?.ToList() ?? new(),
                    DllPath = module.GetType().Assembly.Location, Assembly = module.GetType().Assembly,
                };
                result.Add(info);
                try
                {
                    var section = config.GetSection(SectionKey(module.ModuleId, instance.PluginId));
                    if (info.Environments.Count > 0 && !info.Environments.Contains(environmentName, StringComparer.OrdinalIgnoreCase))
                    { info.State = PluginState.Refused; info.Reason = $"only for environment(s) {string.Join(", ", info.Environments)}; this is '{environmentName}'"; }
                    else if (!section.GetValue("Enabled", false))
                    { info.State = PluginState.Disabled; info.Reason = $"not enabled ({SectionKey(module.ModuleId, instance.PluginId)}:Enabled)"; }
                    else if (!CheckHost(info, module, SafeHost(instance), null, null, section)) { }
                    else
                    {
                        info.Instance = instance;
                        info.Slots.AddRange(PluginRegistry.SafeContributions(info).Select(c => c.Slot).Distinct());
                        info.State = PluginState.Loaded;
                        info.Reason = info.Forced ? info.Reason : "enabled (built in)";
                    }
                }
                catch (Exception ex) { info.State = PluginState.Failed; info.Reason = ex.GetBaseException().Message; }
                Console.WriteLine($"[Plugins] '{info.Id}' built into {info.HostModule}: {info.State} - {info.Reason}");
            }
        }

        if (!Directory.Exists(modulesPath)) return new PluginRegistry(result);

        var manifests = new List<string>();
        foreach (var dir in Directory.GetDirectories(modulesPath))
        {
            var own = Path.Combine(dir, ManifestFile);
            if (File.Exists(own)) manifests.Add(own);
            var sub = Path.Combine(dir, "Plugins");
            if (Directory.Exists(sub))
                manifests.AddRange(Directory.GetDirectories(sub).Select(d => Path.Combine(d, ManifestFile)).Where(File.Exists));
        }

        foreach (var manifestPath in manifests)
        {
            var folder = Path.GetDirectoryName(manifestPath)!;
            PluginManifest? m = null;
            try { m = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(manifestPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
            catch (Exception ex) { Console.WriteLine($"[Plugins] {manifestPath}: unreadable ({ex.Message}), skipped."); }
            if (m == null || string.IsNullOrWhiteSpace(m.Id) || string.IsNullOrWhiteSpace(m.HostModule))
            {
                Console.WriteLine($"[Plugins] {manifestPath}: no Id or HostModule, skipped.");
                continue;
            }

            var info = new PluginInfo { Id = m.Id, Name = m.Name, Version = m.Version, HostModule = m.HostModule, Folder = folder, Environments = m.Environments ?? new() };
            result.Add(info);
            try { TryLoad(info, m, config, environmentName, byId); }
            catch (Exception ex) { info.State = PluginState.Failed; info.Reason = ex.GetBaseException().Message; }

            Console.WriteLine(info.State == PluginState.Loaded
                ? $"[Plugins] Loaded '{info.Id}' v{info.Version} for {info.HostModule} {info.HostVersion} (works with {info.HostRange}{(info.Forced ? ", FORCED" : "")}; {Path.GetFileName(info.DllPath)}, sha256 {info.Sha256?[..12]}…{(info.PinnedHash ? ", pinned" : "")})."
                : $"[Plugins] '{info.Id}' for {info.HostModule}: {info.State} - {info.Reason}");
        }
        return new PluginRegistry(result);
    }

    private static void TryLoad(PluginInfo info, PluginManifest m, IConfiguration config, string env, Dictionary<string, IModule> modules)
    {
        if (!modules.TryGetValue(m.HostModule, out var host))
        { info.State = PluginState.Refused; info.Reason = $"host module '{m.HostModule}' is not loaded"; return; }

        if (info.Environments.Count > 0 && !info.Environments.Contains(env, StringComparer.OrdinalIgnoreCase))
        { info.State = PluginState.Refused; info.Reason = $"only for environment(s) {string.Join(", ", info.Environments)}; this is '{env}'"; return; }

        var section = config.GetSection(SectionKey(m.HostModule, m.Id));
        if (!section.GetValue("Enabled", false))
        { info.State = PluginState.Disabled; info.Reason = $"not enabled ({SectionKey(m.HostModule, m.Id)}:Enabled)"; return; }

        var dll = FindDll(info.Folder, m);
        if (dll == null)
        { info.State = PluginState.Failed; info.Reason = "no plugin DLL in its folder"; return; }
        info.DllPath = dll;

        info.Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant();
        var pinned = section["Sha256"];
        if (!string.IsNullOrWhiteSpace(pinned))
        {
            info.PinnedHash = true;
            if (!string.Equals(pinned.Trim(), info.Sha256, StringComparison.OrdinalIgnoreCase))
            { info.State = PluginState.Refused; info.Reason = $"DLL does not match the pinned Sha256 (file has {info.Sha256})"; return; }
        }

        var alc = new ModuleAssemblyLoadContext(dll);
        ModuleRegistry.Contexts.Add(alc);
        var asm = alc.LoadFromAssemblyPath(dll);
        info.Assembly = asm;
        var viewsDll = dll.Replace(".dll", ".Views.dll");
        if (File.Exists(viewsDll)) info.ViewsAssembly = alc.LoadFromAssemblyPath(viewsDll);

        var type = asm.GetTypes().FirstOrDefault(t => typeof(IModulePlugin).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);
        if (type == null)
        { info.State = PluginState.Failed; info.Reason = $"{Path.GetFileName(dll)} has no IModulePlugin"; return; }

        var instance = (IModulePlugin)Activator.CreateInstance(type)!;
        if (!string.Equals(instance.PluginId, m.Id, StringComparison.OrdinalIgnoreCase))
        { info.State = PluginState.Failed; info.Reason = $"plugin.json says '{m.Id}' but the DLL's plugin is '{instance.PluginId}'"; return; }

        // The parent module: plugin.json and the plugin itself must name the same one, in a version it works with
        var declared = SafeHost(instance);
        if (declared != null && !string.IsNullOrEmpty(declared.ModuleId) && !string.Equals(declared.ModuleId, m.HostModule, StringComparison.OrdinalIgnoreCase))
        { info.State = PluginState.Failed; info.Reason = $"plugin.json says host '{m.HostModule}' but the plugin's Host is '{declared.ModuleId}'"; return; }
        if (!CheckHost(info, host, declared, m.MinHostVersion, m.MaxHostVersion, section)) return;

        info.Instance = instance;
        info.Name ??= instance.Name;
        info.Version = instance.Version?.ToString() ?? info.Version;
        info.Slots.AddRange(PluginRegistry.SafeContributions(info).Select(c => c.Slot).Distinct());
        info.State = PluginState.Loaded;
        if (!info.Forced) info.Reason = "enabled";
    }

    private static Common.Models.ModuleDependency? SafeHost(IModulePlugin p)
    {
        try { return p.Host; } catch { return null; }
    }

    /// <summary>
    /// Checks the host module's version against the plugin's range (plugin.json first, then the plugin's Host).
    /// Outside the range: Refused, unless &lt;Host&gt;:Plugins:&lt;Id&gt;:ForceLoad is true - then it loads, marked Forced.
    /// </summary>
    private static bool CheckHost(PluginInfo info, IModule host, Common.Models.ModuleDependency? declared, string? minText, string? maxText, IConfigurationSection section)
    {
        if (declared != null && !string.IsNullOrEmpty(declared.ModuleId) && !string.Equals(declared.ModuleId, host.ModuleId, StringComparison.OrdinalIgnoreCase))
        { info.State = PluginState.Failed; info.Reason = $"the plugin's Host is '{declared.ModuleId}', not '{host.ModuleId}'"; return false; }

        var min = Version.TryParse(minText, out var mn) ? mn : declared?.MinVersion;
        var max = Version.TryParse(maxText, out var mx) ? mx : declared?.MaxVersion;
        var actual = host.Version;
        info.HostVersion = actual?.ToString();
        info.HostRange = $"{host.ModuleId} {(min == null && max == null ? "any" : $"{min?.ToString() ?? "*"}..{max?.ToString() ?? "*"}")}";
        if (actual == null) return true;

        string? problem = null;
        if (min != null && actual < min) problem = $"needs {host.ModuleId} >= {min}, found {actual}";
        else if (max != null && Above(actual, max)) problem = $"made for {host.ModuleId} up to {max}, found {actual}";
        if (problem == null) return true;

        if (section.GetValue("ForceLoad", false))
        {
            info.Forced = true;
            info.Reason = $"FORCED: {problem} ({section.Path}:ForceLoad)";
            Console.WriteLine($"[Plugins] '{info.Id}': {problem} - loading anyway because {section.Path}:ForceLoad is set.");
            return true;
        }
        info.State = PluginState.Refused;
        info.Reason = $"{problem}; set {section.Path}:ForceLoad = true to load it anyway";
        return false;
    }

    /// <summary>actual > max, comparing only the parts max gives (max 1.0 = any 1.0.x.x is still within).</summary>
    internal static bool Above(Version actual, Version max)
    {
        if (actual.Major != max.Major) return actual.Major > max.Major;
        if (actual.Minor != max.Minor) return actual.Minor > max.Minor;
        if (max.Build < 0) return false;
        if (Math.Max(0, actual.Build) != max.Build) return Math.Max(0, actual.Build) > max.Build;
        if (max.Revision < 0) return false;
        return Math.Max(0, actual.Revision) > max.Revision;
    }

    private static string? FindDll(string folder, PluginManifest m)
    {
        if (!string.IsNullOrWhiteSpace(m.Assembly))
        {
            var p = Path.Combine(folder, m.Assembly);
            return File.Exists(p) ? p : null;
        }
        var byFolder = Path.Combine(folder, Path.GetFileName(folder) + ".dll");
        if (File.Exists(byFolder)) return byFolder;
        var dlls = Directory.GetFiles(folder, "*.dll").Where(f => !f.EndsWith(".Views.dll", StringComparison.OrdinalIgnoreCase)
                                                                   && Path.GetFileName(f).Contains("Plugin", StringComparison.OrdinalIgnoreCase)).ToList();
        return dlls.Count == 1 ? dlls[0] : null;
    }

    /// <summary>Runs a plugin hook; a failure marks the plugin Failed and is logged, the application goes on.</summary>
    public static void Run(PluginInfo p, string hook, Action action)
    {
        if (p.State != PluginState.Loaded) return;
        try { action(); }
        catch (Exception ex)
        {
            p.State = PluginState.Failed;
            p.Reason = $"{hook} failed: {ex.GetBaseException().Message}";
            Console.WriteLine($"[Plugins] '{p.Id}' {p.Reason}");
        }
    }
}
