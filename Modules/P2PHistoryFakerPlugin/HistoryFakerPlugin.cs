using Common.Interfaces.Menu;
using Common.Models;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Microsoft.AspNetCore.Html;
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

    public IViewComponentResult Invoke()
    {
        var p = _clock.Parameters;
        string text = p == null
            ? "History clock: waiting for the time setter (history time runs at real speed)"
            : $"History time {_clock.Now(DateTime.UtcNow):yyyy-MM-dd HH:mm} UTC · {_clock.Phase} · x{_clock.Speed:0.#} · day {_clock.DayOfRun:0.0} of {p.Days:0.#} · run {p.RunId}";
        return new HtmlContentViewComponentResult(new HtmlString(
            $"<div class=\"msg warn\" style=\"margin:4px 8px\"><i class=\"fa-solid fa-clock-rotate-left\"></i> {System.Net.WebUtility.HtmlEncode(text)}</div>"));
    }
}
