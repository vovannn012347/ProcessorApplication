using System.Globalization;
using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule;
using P2PModule.Configuration;
using P2PModule.Models.Network;
using P2PModule.Services.Connection;
using P2PModule.Services.Persistence;

namespace P2PHistoryFakerPlugin.Services;

/// <summary>
/// Keeps the swarm on one history clock. The setter creates the run's clock parameters (saved, so a restart continues
/// the run) and every node that has them sends them to its connected nodes every BeaconSeconds; a node takes the newest
/// parameters of the setter it follows and saves them too. Nodes without parameters stand still at the start time.
/// </summary>
public class ClockSyncService : BackgroundService
{
    public const string Command = "HistoryFakerClock";

    private readonly HistoryClock _clock;
    private readonly IOptionsMonitor<FakerSettings> _settings;
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly INodeIdentityService _identity;
    private readonly IP2PRouterService _router;
    private readonly IPeerConnectionManager _connections;
    private readonly ILogger<ClockSyncService> _logger;

    public ClockSyncService(HistoryClock clock, IOptionsMonitor<FakerSettings> settings, IOptionsMonitor<P2PSettings> p2p,
        INodeIdentityService identity, IP2PRouterService router, IPeerConnectionManager connections, ILogger<ClockSyncService> logger)
    {
        _clock = clock; _settings = settings; _p2p = p2p; _identity = identity; _router = router; _connections = connections; _logger = logger;
    }

    public bool IsSetter
    {
        get
        {
            var s = _settings.CurrentValue;
            if (!string.IsNullOrWhiteSpace(s.SetterNodeId))
                return string.Equals(s.SetterNodeId.Trim(), _identity.NodeId, StringComparison.OrdinalIgnoreCase);
            return string.Equals(s.Role, "Setter", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>The setter this node follows (empty: any).</summary>
    public string FollowedSetter
    {
        get
        {
            var s = _settings.CurrentValue;
            return (!string.IsNullOrWhiteSpace(s.TimeSource) ? s.TimeSource : s.SetterNodeId)?.Trim() ?? string.Empty;
        }
    }

    public DateTime? LastBeaconFromUtc { get; private set; }
    public string? LastBeaconFrom { get; private set; }

    private string StateFile => Path.Combine(_p2p.CurrentValue.DataStoragePath, "history_faker", "clock.json");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _router.RegisterCommandHandler(Command, HandleBeaconAsync);

        var cfg = _settings.CurrentValue;
        var saved = Load();
        if (saved != null && string.Equals(saved.RunId, cfg.RunId, StringComparison.Ordinal))
        {
            _clock.Apply(saved);
            _logger.LogInformation("[History faker] Continuing run {Run}: history {Now:yyyy-MM-dd HH:mm} (day {Day:0.0} of {Days}).", saved.RunId, _clock.Now(DateTime.UtcNow), _clock.DayOfRun, saved.Days);
        }
        else if (IsSetter)
        {
            var now = DateTime.UtcNow;
            var p = new ClockParameters
            {
                RunId = cfg.RunId,
                SetterId = _identity.NodeId,
                Version = now.Ticks,
                StartRealUtc = now.AddSeconds(Math.Max(0, cfg.StartDelaySeconds)),
                StartHistoryUtc = ParseStart(cfg.StartHistoryUtc) ?? new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc),
                Days = cfg.Days,
                FastSpeed = cfg.FastSpeed,
                WindowSpeed = cfg.WindowSpeed,
                WindowStartMinute = ParseMinute(cfg.WindowStart),
                WindowMinutes = cfg.WindowMinutes,
            };
            if (cfg.WaitForStart)
            {
                p.Held = true;
                p.HeldRealUtc = now;
                p.HeldHistoryUtc = p.StartHistoryUtc.AddSeconds(-Math.Max(0, cfg.StartDelaySeconds));
            }
            _clock.Apply(p);
            Save(p);
            if (p.Held)
                _logger.LogInformation("[History faker] New run {Run} as the time setter, HELD: history runs at real speed until Start is pressed (History clock page, or swarm history-start).", p.RunId);
            else
                _logger.LogInformation("[History faker] New run {Run} as the time setter: history starts at {Start:yyyy-MM-dd HH:mm} in {Delay} s, {Days} days, x{Fast} (window x{Window}).",
                    p.RunId, p.StartHistoryUtc, cfg.StartDelaySeconds, p.Days, p.FastSpeed, p.WindowSpeed);
        }
        else
        {
            _logger.LogInformation("[History faker] Waiting for the time setter{Setter}; history time runs at real speed from the configured start until then.",
                string.IsNullOrEmpty(FollowedSetter) ? "" : " " + FollowedSetter);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await BroadcastAsync(null); }
            catch (Exception ex) { _logger.LogDebug(ex, "[History faker] Beacon round failed."); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.BeaconSeconds)), stoppingToken);
        }
    }

    /// <summary>Setter: starts a held run now. History goes on from where it is (it never jumps back: the start is put
    /// a few seconds ahead of the current history time), fast from then on; the new version reaches every node.</summary>
    public async Task<string> StartRunAsync()
    {
        if (!IsSetter) return "not the time setter";
        var cur = _clock.Parameters;
        if (cur == null) return "no run";
        if (!cur.Held) return "already started";
        var now = DateTime.UtcNow;
        var hNow = _clock.Now(now);
        const int lead = 10;
        var p = new ClockParameters
        {
            RunId = cur.RunId, SetterId = cur.SetterId, Version = now.Ticks,
            StartRealUtc = now.AddSeconds(lead),
            StartHistoryUtc = hNow.AddSeconds(lead),   // continuous: before StartRealUtc history still runs at real speed
            Days = cur.Days, FastSpeed = cur.FastSpeed, WindowSpeed = cur.WindowSpeed,
            WindowStartMinute = cur.WindowStartMinute, WindowMinutes = cur.WindowMinutes,
            Held = false,
        };
        _clock.Apply(p);
        Save(p);
        _logger.LogInformation("[History faker] Run {Run} STARTED: fast history from {Start:yyyy-MM-dd HH:mm:ss} in {Lead} s.", p.RunId, p.StartHistoryUtc, lead);
        await BroadcastAsync(null);
        return "started";
    }

    private async Task BroadcastAsync(string? except)
    {
        var p = _clock.Parameters;
        if (p == null) return;
        string payload = JsonSerializer.Serialize(p);
        var targets = _connections.GetActiveConnections().Select(c => c?.NodeId).Where(id => !string.IsNullOrEmpty(id) &&
            !string.Equals(id, except, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var id in targets)
        {
            try { await _router.SendMessage(id!, Command, payload); }
            catch { }
        }
    }

    private Task<string> HandleBeaconAsync(string senderNodeId, P2PPacketEnvelope frame, CancellationToken ct)
    {
        ClockParameters? p = null;
        try { p = JsonSerializer.Deserialize<ClockParameters>(frame.SerializedPayload ?? string.Empty); } catch { }
        if (p == null || string.IsNullOrEmpty(p.SetterId)) return Task.FromResult("BAD");
        if (IsSetter) return Task.FromResult("I_AM_THE_SETTER");

        var follow = FollowedSetter;
        if (!string.IsNullOrEmpty(follow) && !string.Equals(follow, p.SetterId, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult("NOT_MY_SETTER");
        if (!string.Equals(p.RunId, _settings.CurrentValue.RunId, StringComparison.Ordinal))
            return Task.FromResult("OTHER_RUN");

        LastBeaconFrom = senderNodeId;
        LastBeaconFromUtc = DateTime.UtcNow;
        var current = _clock.Parameters;
        if (current != null && current.Version >= p.Version) return Task.FromResult("OK");

        try { _clock.Apply(p); }
        catch (Exception ex) { return Task.FromResult("BAD:" + ex.Message); }
        Save(p);
        _logger.LogInformation("[History faker] Clock of run {Run} from setter {Setter} (via {Sender}): history now {Now:yyyy-MM-dd HH:mm}, {Phase}.",
            p.RunId, p.SetterId, senderNodeId, _clock.Now(DateTime.UtcNow), _clock.Phase);
        _ = Task.Run(() => BroadcastAsync(senderNodeId));   // pass it on right away
        return Task.FromResult("APPLIED");
    }

    private ClockParameters? Load()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize<ClockParameters>(File.ReadAllText(StateFile)) : null; }
        catch (Exception ex) { _logger.LogWarning("[History faker] Saved clock unreadable ({Error}); ignored.", ex.Message); return null; }
    }

    private void Save(ClockParameters p)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { _logger.LogWarning("[History faker] Could not save the clock: {Error}", ex.Message); }
    }

    public static DateTime? ParseStart(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public static double ParseMinute(string? hhmm) =>
        TimeSpan.TryParse(hhmm, CultureInfo.InvariantCulture, out var t) ? t.TotalMinutes : 22 * 60 + 50;
}
