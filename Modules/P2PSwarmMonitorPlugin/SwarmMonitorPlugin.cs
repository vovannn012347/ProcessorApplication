using Common.Interfaces.Menu;
using Common.Models;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using P2PSwarmMonitorPlugin.Services;

using ProcessorApplication.Infrastructure.Plugins;

namespace P2PSwarmMonitorPlugin;

/// <summary>
/// Monitoring plugin of the P2P module: one page that gathers every node's status (time, consensus, links, its ratings
/// of the others, today's penalties, recent warnings) over the mesh, with a direct HTTP fallback to nodes the mesh
/// cannot reach (their advertised endpoints; loopback only - the test stand). A node answers status requests only when
/// the plugin is enabled on it, and over the mesh only to nodes the access rules let connect.
/// Settings: P2P:Plugins:SwarmMonitor (see MonitorSettings).
/// </summary>
public class SwarmMonitorPlugin : IModulePlugin
{
    public string PluginId => "SwarmMonitor";
    public string Name => "Swarm monitor";
    public Version Version => new(1, 0, 0, 0);

    public ModuleDependency Host => new() { ModuleId = "P2P", MinVersion = new Version(1, 0, 0, 0), MaxVersion = new Version(1, 0) };

    public void ConfigureServices(IServiceCollection services, IConfiguration pluginConfig, IConfiguration moduleConfig)
    {
        services.Configure<MonitorSettings>(pluginConfig);
        var warnings = new RecentWarnings();
        services.AddSingleton(warnings);
        services.AddSingleton<ILoggerProvider>(new RecentWarningsLoggerProvider(warnings));   // keeps the latest warnings for the status
        services.AddSingleton<NodeStatusBuilder>();
        services.AddSingleton<SwarmCollector>();
        services.AddHostedService(sp => sp.GetRequiredService<SwarmCollector>());
        services.AddHttpClient(SwarmCollector.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(4));
    }

    public void ConfigureEndpoints(IEndpointRouteBuilder endpoints)
    {
        // Direct status for the HTTP fallback: loopback callers only (the test stand), no node identity to check
        endpoints.MapGet(SwarmCollector.HttpStatusPath, async ctx =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip == null || !System.Net.IPAddress.IsLoopback(ip)) { ctx.Response.StatusCode = 403; return; }
            var status = ctx.RequestServices.GetRequiredService<NodeStatusBuilder>().Build();
            await ctx.Response.WriteAsJsonAsync(status);
        });
    }

    public IEnumerable<MenuItemViewModel> GetMenuItems(IServiceProvider services) => new[]
    {
        new MenuItemViewModel { Name = "Swarm monitor", IconClass = "fa-solid fa-satellite-dish", Url = "/P2P/SwarmMonitor/Index", Roles = "Admin,NetworkAdmin" }
    };
}
