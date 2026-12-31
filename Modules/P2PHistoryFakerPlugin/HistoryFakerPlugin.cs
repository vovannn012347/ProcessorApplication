using Common.Interfaces.Menu;
using Common.Models;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewComponents;

using P2PHistoryFakerPlugin.Services;

using P2PModule;

using ProcessorApplication.Infrastructure.Plugins;

namespace P2PHistoryFakerPlugin;

/// <summary>
/// Test-bench plugin of the P2P module (swarm environment only): runs P2P on a fast, swarm-wide history clock and
/// generates each node's own background history, so multi-day rating runs take minutes. What really happens
/// (connections, challenges, consensus, bad-node behaviour) still happens, stamped with history time.
/// Settings: P2P:Plugins:HistoryFaker (see FakerSettings).
/// </summary>
public class HistoryFakerPlugin : IModulePlugin
{
    public string PluginId => "HistoryFaker";
    public string Name => "History faker (test bench)";
    public Version Version => new(1, 0, 0, 0);

    /// <summary>Parent: the P2P module, any 1.0.x.x (it hooks into P2PTime and the rating service). A newer P2P refuses
    /// the plugin until it is checked against it, or until P2P:Plugins:HistoryFaker:ForceLoad is set.</summary>
    public ModuleDependency Host => new() { ModuleId = "P2P", MinVersion = new Version(1, 0, 0, 0), MaxVersion = new Version(1, 0) };

    public void ConfigureServices(IServiceCollection services, IConfiguration pluginConfig, IConfiguration moduleConfig)
    {
        services.Configure<FakerSettings>(pluginConfig);
        var settings = pluginConfig.Get<FakerSettings>() ?? new FakerSettings();

        // Until the setter's clock arrives (or a saved one is loaded) history runs at real speed from the configured start
        var standstill = ClockSyncService.ParseStart(settings.StartHistoryUtc) ?? DateTime.UtcNow;
        var clock = new HistoryClock(standstill);
        P2PTime.Use(clock);   // before any P2P service starts: everything kept from now on is in history time
        services.AddSingleton(clock);

        services.AddSingleton<ClockSyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<ClockSyncService>());
        services.AddSingleton<HistoryGenerator>();
        services.AddHostedService(sp => sp.GetRequiredService<HistoryGenerator>());
    }

    public IEnumerable<MenuItemViewModel> GetMenuItems(IServiceProvider services) => new[]
    {
        new MenuItemViewModel { Name = "History clock", IconClass = "fa-solid fa-clock-rotate-left", Url = "/P2P/HistoryFaker/Index", Roles = "Admin" }
    };

    /// <summary>The banner's text, polled by the banner itself (the layout is not reloaded by in-page navigation).
    /// Nothing secret: the same line every page shows.</summary>
    public void ConfigureEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(HistoryClockBannerViewComponent.TextPath, (HistoryClock clock) => Results.Text(HistoryClockBannerViewComponent.Text(clock)))
            .AllowAnonymous();   // otherwise the sign-in check answers with the login page
        // Start a held run from the same machine (swarm.py history-start): loopback callers only
        endpoints.MapPost("/p2p/history-faker/start", async (HttpContext ctx, ClockSyncService sync) =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip == null || !System.Net.IPAddress.IsLoopback(ip)) return Results.StatusCode(403);
            return Results.Text(await sync.StartRunAsync());
        }).AllowAnonymous();
    }

    public IEnumerable<PluginSlotContribution> GetUiContributions() => new[]
    {
        new PluginSlotContribution(PluginSlots.LayoutTop, "HistoryClockBanner")
    };
}

/// <summary>One line above every page: history time, speed, phase, day of the run.</summary>
[ViewComponent(Name = "HistoryClockBanner")]
public class HistoryClockBannerViewComponent : ViewComponent
{
    private readonly HistoryClock _clock;
    public HistoryClockBannerViewComponent(HistoryClock clock) => _clock = clock;

    public const string TextPath = "/p2p/history-faker/clock";

    public static string Text(HistoryClock clock)
    {
        var p = clock.Parameters;
        return p == null
            ? "History clock: waiting for the time setter (history time runs at real speed)"
            : $"History time {clock.Now(DateTime.UtcNow):yyyy-MM-dd HH:mm} UTC · {clock.Phase} · x{clock.Speed:0.#} · day {clock.DayOfRun:0.0} of {p.Days:0.#} · run {p.RunId}";
    }

    public IViewComponentResult Invoke()
    {
        string path = (HttpContext?.Request.PathBase.Value ?? "") + TextPath;
        // The banner sits in the layout, which in-page (ajax) navigation never reloads: it refreshes itself every 5 s
        string script = "<script>(function(){if(window.__historyBannerTimer)return;" +
            "window.__historyBannerTimer=setInterval(function(){var el=document.getElementById('historyClockText');if(!el)return;" +
            $"fetch('{path}',{{cache:'no-store'}}).then(function(r){{return r.ok?r.text():null;}}).then(function(t){{if(t&&t.indexOf('<')<0)el.textContent=t;}}).catch(function(){{}});" +
            "},5000);})();</script>";
        return new HtmlContentViewComponentResult(new HtmlString(
            $"<div class=\"msg warn\" style=\"margin:4px 8px\"><i class=\"fa-solid fa-clock-rotate-left\"></i> <span id=\"historyClockText\">{System.Net.WebUtility.HtmlEncode(Text(_clock))}</span></div>" + script));
    }
}
