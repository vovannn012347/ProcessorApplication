using P2PModule;

namespace P2PHistoryFakerPlugin.Services;

/// <summary>
/// Everything needed to compute history time from real time. History time is a fixed function of these and the real
/// clock, so every node that has the same parameters has the same history time - the setter sends them once in a while,
/// nothing drifts between beacons.
/// </summary>
public class ClockParameters
{
    public string RunId { get; set; } = string.Empty;
    public string SetterId { get; set; } = string.Empty;
    /// <summary>Bigger = newer (a new run).</summary>
    public long Version { get; set; }
    public DateTime StartRealUtc { get; set; }
    public DateTime StartHistoryUtc { get; set; }
    public double Days { get; set; }
    public double FastSpeed { get; set; }
    public double WindowSpeed { get; set; }
    /// <summary>Window start, minutes after midnight (history time).</summary>
    public double WindowStartMinute { get; set; }
    public double WindowMinutes { get; set; }

    public DateTime EndHistoryUtc => StartHistoryUtc.AddDays(Math.Max(0, Days));
}

/// <summary>
/// The history clock: before the run starts it stands at the start time, then runs FastSpeed outside the consensus
/// window and WindowSpeed inside it, and stops at the end of the run. Without parameters it stands still.
/// </summary>
public class HistoryClock : IP2PTimeSource
{
    private readonly object _lock = new();
    private ClockParameters? _p;
    private DateTime _standstill;
    // last computed segment start (real, history): the clock only moves forward, so computing goes on from here
    private DateTime _segReal, _segHistory;

    public HistoryClock(DateTime standstill) => _standstill = standstill;

    public ClockParameters? Parameters { get { lock (_lock) return _p; } }

    public void Apply(ClockParameters p)
    {
        if (p.FastSpeed <= 0 || p.WindowSpeed <= 0) throw new ArgumentException("speeds must be > 0");
        lock (_lock)
        {
            _p = p;
            _segReal = p.StartRealUtc;
            _segHistory = p.StartHistoryUtc;
        }
    }

    public void SetStandstill(DateTime history) { lock (_lock) _standstill = history; }

    public DateTime Now(DateTime realUtc)
    {
        lock (_lock)
        {
            var p = _p;
            if (p == null) return _standstill;
            if (realUtc <= p.StartRealUtc) return p.StartHistoryUtc;
            if (realUtc < _segReal) { _segReal = p.StartRealUtc; _segHistory = p.StartHistoryUtc; }   // real clock went back

            var end = p.EndHistoryUtc;
            DateTime r = _segReal, h = _segHistory;
            for (int guard = 0; guard < 100000; guard++)
            {
                if (h >= end) return end;
                double speed = InWindow(p, h) ? p.WindowSpeed : p.FastSpeed;
                var boundary = NextBoundary(p, h);
                if (boundary > end) boundary = end;
                double realSecondsToBoundary = (boundary - h).TotalSeconds / speed;
                var reachedAt = r.AddSeconds(realSecondsToBoundary);
                if (reachedAt > realUtc)
                    return h.AddSeconds((realUtc - r).TotalSeconds * speed);
                r = reachedAt; h = boundary;
                _segReal = r; _segHistory = h;
            }
            return h;
        }
    }

    public double Speed
    {
        get
        {
            var p = Parameters;
            if (p == null) return 0;
            var real = DateTime.UtcNow;
            if (real <= p.StartRealUtc) return 0;
            var h = Now(real);
            if (h >= p.EndHistoryUtc) return 0;
            return InWindow(p, h) ? p.WindowSpeed : p.FastSpeed;
        }
    }

    /// <summary>"before start", "fast", "window", "ended" or "no parameters".</summary>
    public string Phase
    {
        get
        {
            var p = Parameters;
            if (p == null) return "no parameters";
            var real = DateTime.UtcNow;
            if (real <= p.StartRealUtc) return "before start";
            var h = Now(real);
            if (h >= p.EndHistoryUtc) return "ended";
            return InWindow(p, h) ? "window" : "fast";
        }
    }

    public double DayOfRun
    {
        get
        {
            var p = Parameters;
            return p == null ? 0 : Math.Max(0, (Now(DateTime.UtcNow) - p.StartHistoryUtc).TotalDays);
        }
    }

    public static bool InWindow(ClockParameters p, DateTime h)
    {
        double m = h.TimeOfDay.TotalMinutes;
        double start = p.WindowStartMinute, endM = p.WindowStartMinute + p.WindowMinutes;
        if (endM <= 1440) return m >= start && m < endM;
        return m >= start || m < endM - 1440;   // the window crosses midnight
    }

    private static DateTime NextBoundary(ClockParameters p, DateTime h)
    {
        var day = h.Date;
        DateTime best = DateTime.MaxValue;
        foreach (var offsetDays in new[] { -1, 0, 1 })
        {
            var start = day.AddDays(offsetDays).AddMinutes(p.WindowStartMinute);
            var endT = start.AddMinutes(p.WindowMinutes);
            if (start > h && start < best) best = start;
            if (endT > h && endT < best) best = endT;
        }
        return best == DateTime.MaxValue ? h.AddDays(1) : best;
    }
}
