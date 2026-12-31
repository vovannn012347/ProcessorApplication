using Microsoft.AspNetCore.Mvc;

using P2PHistoryFakerPlugin.Services;

using ProcessorApplication.Attributes;
using ProcessorApplication.Utils;

using Microsoft.Extensions.Options;

namespace P2PHistoryFakerPlugin.Controllers;

public class HistoryFakerViewModel
{
    public ClockParameters? Parameters { get; init; }
    public DateTime HistoryNow { get; init; }
    public string Phase { get; init; } = string.Empty;
    public double Speed { get; init; }
    public double DayOfRun { get; init; }
    public bool IsSetter { get; init; }
    public string FollowedSetter { get; init; } = string.Empty;
    public string? LastBeaconFrom { get; init; }
    public DateTime? LastBeaconUtc { get; init; }
    public long Handshakes { get; init; }
    public long Noise { get; init; }
    public long Suspicious { get; init; }
    public FakerSettings Settings { get; init; } = new();
}

/// <summary>/P2P/HistoryFaker/Index: the history clock and the generated history of this node.</summary>
[AdminAccess]
[ModuleRoute("P2P")]
[Route("/[area]/[controller]/[action]/{id?}")]
public class HistoryFakerController : Controller
{
    private readonly HistoryClock _clock;
    private readonly ClockSyncService _sync;
    private readonly HistoryGenerator _gen;
    private readonly IOptionsMonitor<FakerSettings> _settings;

    public HistoryFakerController(HistoryClock clock, ClockSyncService sync, HistoryGenerator gen, IOptionsMonitor<FakerSettings> settings)
    {
        _clock = clock; _sync = sync; _gen = gen; _settings = settings;
    }

    [HttpGet]
    public IActionResult Index()
    {
        var model = new HistoryFakerViewModel
        {
            Parameters = _clock.Parameters,
            HistoryNow = _clock.Now(DateTime.UtcNow),
            Phase = _clock.Phase,
            Speed = _clock.Speed,
            DayOfRun = _clock.DayOfRun,
            IsSetter = _sync.IsSetter,
            FollowedSetter = _sync.FollowedSetter,
            LastBeaconFrom = _sync.LastBeaconFrom,
            LastBeaconUtc = _sync.LastBeaconFromUtc,
            Handshakes = _gen.Handshakes,
            Noise = _gen.Noise,
            Suspicious = _gen.Suspicious,
            Settings = _settings.CurrentValue,
        };
        return Request.IsAjaxRequest() ? PartialView(model) : View(model);
    }

    /// <summary>Starts a held run (setter only).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Start()
    {
        var result = await _sync.StartRunAsync();
        return Json(new { result });
    }
}
