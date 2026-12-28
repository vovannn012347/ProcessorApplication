namespace P2PModule;

/// <summary>Where the P2P module's history time comes from (normally the system clock; a plugin can replace it).</summary>
public interface IP2PTimeSource
{
    /// <summary>History time for this real (system) UTC time.</summary>
    DateTime Now(DateTime realUtc);
    /// <summary>History seconds per real second right now (0 = stopped).</summary>
    double Speed { get; }
}

/// <summary>
/// History time of the P2P module: what goes into what is kept and passed on - day keys and their signatures, record
/// times, last-seen, consensus days and epochs, rating evidence and its decay, the rating journal. Transport and
/// liveness (timeouts, retries, signed-request freshness, link keys) stay on the real clock (DateTime.UtcNow).
/// Without a time source (the normal case) both are the same.
/// </summary>
public static class P2PTime
{
    private static volatile IP2PTimeSource? _source;

    /// <summary>Replaces the history clock (null: back to the system clock).</summary>
    public static void Use(IP2PTimeSource? source) => _source = source;

    public static bool IsVirtual => _source != null;
    public static IP2PTimeSource? Source => _source;

    public static DateTime UtcNow
    {
        get
        {
            var s = _source;
            if (s == null) return DateTime.UtcNow;
            try { return s.Now(DateTime.UtcNow); } catch { return DateTime.UtcNow; }
        }
    }

    public static string Today => UtcNow.ToString("yyyy-MM-dd");

    /// <summary>History seconds per real second (1 without a time source).</summary>
    public static double Speed
    {
        get
        {
            var s = _source;
            if (s == null) return 1;
            try { return Math.Max(0, s.Speed); } catch { return 1; }
        }
    }

    /// <summary>
    /// Real time to wait for <paramref name="historySpan"/> of history time to pass: shorter when history runs fast,
    /// never longer than the span itself, at least <paramref name="min"/> (default 200 ms); 1 s polls while stopped.
    /// </summary>
    public static TimeSpan RealDelay(TimeSpan historySpan, TimeSpan? min = null)
    {
        var floor = min ?? TimeSpan.FromMilliseconds(200);
        double speed = Speed;
        if (speed <= 0) return historySpan < TimeSpan.FromSeconds(1) ? historySpan : TimeSpan.FromSeconds(1);
        if (speed <= 1) return historySpan;
        var real = TimeSpan.FromTicks((long)(historySpan.Ticks / speed));
        if (real < floor) real = floor;
        return real < historySpan ? real : historySpan;
    }

    /// <summary>A history-time tolerance of at least <paramref name="historyMin"/> and at least <paramref name="realMin"/> of real time.</summary>
    public static TimeSpan Tolerance(TimeSpan historyMin, TimeSpan realMin)
    {
        var scaled = TimeSpan.FromTicks((long)Math.Min(TimeSpan.MaxValue.Ticks / 4.0, realMin.Ticks * Math.Max(1, Speed)));
        return scaled > historyMin ? scaled : historyMin;
    }
}
