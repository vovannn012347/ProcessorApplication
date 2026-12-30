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
/// Monitoring plugin of the P2P module. Every node pushes its status (time, consensus, links, its ratings of the
/// others, today's penalties, recent warnings) to one collector node over the mesh - relayed where there is no direct
/// link - with a direct HTTP fallback (loopback endpoints only - the test stand). The collector shows them on one page
/// and records the run (swarm_monitor/reports.jsonl). Without a collector the page asks every node when opened.
/// Nodes accept / answer only nodes their access rules let connect.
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
        services.AddSingleton<ReportStore>();
        services.AddSingleton<SwarmCollector>();
        services.AddHostedService(sp => sp.GetRequiredService<SwarmCollector>());
        // No redirects: a redirect to the login page must not look like a delivered push
        services.AddHttpClient(SwarmCollector.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(4))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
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
        }).AllowAnonymous();   // loopback-checked above; without this the sign-in check redirects to the login page
        // HTTP push to the collector, for nodes the mesh can't carry: loopback callers only
        endpoints.MapPost(SwarmCollector.HttpPushPath, async ctx =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip == null || !System.Net.IPAddress.IsLoopback(ip)) { ctx.Response.StatusCode = 403; return; }
            NodeStatus? status = null;
            try { status = await ctx.Request.ReadFromJsonAsync<NodeStatus>(SwarmCollector.Json); } catch { }
            bool ok = ctx.RequestServices.GetRequiredService<SwarmCollector>().AcceptHttpPush(status);
            ctx.Response.StatusCode = ok ? 200 : 409;
            await ctx.Response.WriteAsync(ok ? "OK" : "REJECTED");
        }).AllowAnonymous();
    }

    public IEnumerable<MenuItemViewModel> GetMenuItems(IServiceProvider services) => new[]
    {
        new MenuItemViewModel { Name = "Swarm monitor", IconClass = "fa-solid fa-satellite-dish", Url = "/P2P/SwarmMonitor/Index", Roles = "Admin,NetworkAdmin" }
    };
}
