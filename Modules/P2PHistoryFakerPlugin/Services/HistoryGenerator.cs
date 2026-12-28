using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PHistoryFakerPlugin.Services;

/// <summary>
/// Generates this node's own history while history time runs: background handshakes with the nodes it knows (positive
/// evidence, last-seen), rare minor faults against honest nodes (noise) and the configured suspicious behaviour of
/// chosen nodes. Written through the normal rating service at the current history time, so it is this node's own
/// evidence like any other: kept, decayed, put into its signed trust bundles and passed on - no node can tell it from
/// observed evidence. Real events (connections, challenges, consensus) keep happening alongside it.
/// </summary>
public class HistoryGenerator : BackgroundService
{
    private readonly HistoryClock _clock;
    private readonly IOptionsMonitor<FakerSettings> _settings;
    private readonly IRatingService _rating;
    private readonly IPeerTracker _peers;
    private readonly INodeIdentityService _identity;
    private readonly ILogger<HistoryGenerator> _logger;
    private Random? _rng;

    public long Handshakes { get; private set; }
    public long Noise { get; private set; }
    public long Suspicious { get; private set; }

    public HistoryGenerator(HistoryClock clock, IOptionsMonitor<FakerSettings> settings, IRatingService rating, IPeerTracker peers,
        INodeIdentityService identity, ILogger<HistoryGenerator> logger)
    {
        _clock = clock; _settings = settings; _rating = rating; _peers = peers; _identity = identity; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTime last = P2PTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(250, stoppingToken);
            var cfg = _settings.CurrentValue.Generator;
            var now = P2PTime.UtcNow;
            if (now <= last) continue;
            var span = now - last;
            last = now;
            if (!cfg.Enabled || _clock.Parameters == null) continue;
            if (span > TimeSpan.FromHours(6)) span = TimeSpan.FromHours(6);   // a long stall is not caught up in one go
            try { Generate(cfg, span.TotalDays); }
            catch (Exception ex) { _logger.LogDebug(ex, "[History faker] Generation step failed."); }
        }
    }

    private void Generate(GeneratorSettings cfg, double days)
    {
        _rng ??= new Random(HashCode.Combine(cfg.Seed, StableHash(_identity.NodeId)));
        var self = _identity.NodeId;
        var known = _peers.GetLastSeenNodes((a, b) => b.LastSeen.CompareTo(a.LastSeen))
            .Select(n => n.Identity?.NodeId).Where(id => !string.IsNullOrEmpty(id) && !string.Equals(id, self, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(Math.Max(1, cfg.MaxNodes)).Cast<string>().ToList();

        foreach (var id in known)
        {
            for (int i = Poisson(cfg.HandshakesPerDay * days); i > 0; i--)
            {
                _rating.Record(id, TrustEvent.Handshake, "handshake");
                _ = _peers.UpdatePeerActivityAsync(id);
                Handshakes++;
            }
            if (Poisson(cfg.NoisePerNodePerDay * days) > 0)
            {
                _rating.Record(id, TrustEvent.Misbehaviour, "malformed request");
                Noise++;
            }
        }

        double day = _clock.DayOfRun;
        foreach (var s in cfg.Suspicious)
        {
            if (string.IsNullOrWhiteSpace(s.NodeId) || string.Equals(s.NodeId, self, StringComparison.OrdinalIgnoreCase)) continue;
            if (day < s.FromDay || (s.ToDay > 0 && day > s.ToDay)) continue;
            if (!known.Contains(s.NodeId, StringComparer.OrdinalIgnoreCase)) continue;   // we only see nodes we know
            if (!Enum.TryParse<TrustEvent>(s.Kind, true, out var ev) || ev == TrustEvent.Handshake) continue;
            for (int i = Poisson(s.PerDay * days); i > 0; i--)
            {
                _rating.Record(s.NodeId, ev, ev switch
                {
                    TrustEvent.ChallengeFailed => "double-blind challenge failed",
                    TrustEvent.Slander => "reports far from the other reporters",
                    TrustEvent.Trapdoor => "equivocation: two signed versions of its record",
                    _ => "replayed signed request",
                });
                Suspicious++;
            }
        }
    }

    private int Poisson(double lambda)
    {
        if (lambda <= 0) return 0;
        if (lambda > 30) return Math.Max(0, (int)Math.Round(lambda + Math.Sqrt(lambda) * Gaussian()));
        double l = Math.Exp(-lambda), p = 1; int k = 0;
        do { k++; p *= _rng!.NextDouble(); } while (p > l);
        return k - 1;
    }

    private double Gaussian()
    {
        double u1 = 1.0 - _rng!.NextDouble(), u2 = _rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }

    private static int StableHash(string s)
    {
        unchecked { int h = 23; foreach (var c in s ?? "") h = h * 31 + c; return h; }
    }
}
