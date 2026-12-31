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
    /// <summary>Waiting for the start command (WaitForStart): history runs at real speed from HeldHistoryUtc at
    /// HeldRealUtc, so every node - wherever and whenever it started - is on the same clock until the run begins.</summary>
    public bool Held { get; set; }
    public DateTime HeldRealUtc { get; set; }
    public DateTime HeldHistoryUtc { get; set; }

    public DateTime EndHistoryUtc => StartHistoryUtc.AddDays(Math.Max(0, Days));
}

/// <summary>
/// The history clock: before the run starts it runs at real speed up to the start time, then FastSpeed outside the
/// consensus window and WindowSpeed inside it, and after the run at real speed again. It never stands still and never
/// gives the same time twice: a node re-signing its record at an unchanged time would look like equivocation (two
/// different records signed for the same moment) and be punished as a trapdoor.
/// </summary>
public class HistoryClock : IP2PTimeSource
{
    private readonly object _lock = new();
    private ClockParameters? _p;
    private DateTime _standstill;
    // last computed segment start (real, history): the clock only moves forward, so computing goes on from here
    private DateTime _segReal, _segHistory;
    // without parameters: real speed from the configured start, counted from when this node started
    private readonly DateTime _createdReal = DateTime.UtcNow;
    // last time given out: every call returns a later one
    private DateTime _last = DateTime.MinValue;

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
            var t = Compute(realUtc);
            if (t <= _last) t = _last.AddTicks(1);
            _last = t;
            return t;
        }
    }

    private DateTime Compute(DateTime realUtc)
    {
        {
            var p = _p;
            if (p == null) return _standstill + (realUtc - _createdReal);
            if (p.Held) return p.HeldHistoryUtc + (realUtc - p.HeldRealUtc);
            if (realUtc <= p.StartRealUtc) return p.StartHistoryUtc - (p.StartRealUtc - realUtc);
            if (realUtc < _segReal) { _segReal = p.StartRealUtc; _segHistory = p.StartHistoryUtc; }   // real clock went back

            var end = p.EndHistoryUtc;
            DateTime r = _segReal, h = _segHistory;
            for (int guard = 0; guard < 100000; guard++)
            {
                if (h >= end) return h + (realUtc - r);   // after the run: real speed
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
            if (p == null || p.Held) return 1;
            var real = DateTime.UtcNow;
            if (real <= p.StartRealUtc) return 1;
            var h = Now(real);
            if (h >= p.EndHistoryUtc) return 1;
            return InWindow(p, h) ? p.WindowSpeed : p.FastSpeed;
        }
    }

    /// <summary>"waiting for start", "before start", "fast", "window", "ended" or "no parameters".</summary>
    public string Phase
    {
        get
        {
            var p = Parameters;
            if (p == null) return "no parameters";
            if (p.Held) return "waiting for start";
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
            return p == null || p.Held ? 0 : Math.Max(0, (Now(DateTime.UtcNow) - p.StartHistoryUtc).TotalDays);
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
