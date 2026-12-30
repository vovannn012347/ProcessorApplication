using System.Collections.Concurrent;
using System.Text.Json;

using Microsoft.Extensions.Options;

using P2PModule.Configuration;

namespace P2PSwarmMonitorPlugin.Services;

/// <summary>A report as the collector keeps it: who, how it arrived, when, and the status.</summary>
public class StoredReport
{
    public string NodeId { get; set; } = string.Empty;
    public string Via { get; set; } = "mesh";
    public DateTime ReceivedUtc { get; set; }
    public NodeStatus Status { get; set; } = new();
}

/// <summary>One line of reports.jsonl - the run's record, compact (no warning texts).</summary>
public class ReportLine
{
    public DateTime Rt { get; set; }             // real time received
    public DateTime Ht { get; set; }             // the reporting node's history time
    public string N { get; set; } = string.Empty;
    public string Via { get; set; } = string.Empty;
    public string? Kd { get; set; }              // key day
    public int L { get; set; }                   // links
    public bool B { get; set; }                  // consensus busy
    public int? Held { get; set; }
    public int? Known { get; set; }
    public string? Fin { get; set; }             // last finished consensus day
    public Dictionary<string, double> R { get; set; } = new();     // its ratings of the others
    public Dictionary<string, int> P { get; set; } = new();        // today's penalties
    public long W { get; set; }                  // warnings total
}

/// <summary>Collector side: the latest report of every node, and the run's record on disk.</summary>
public class ReportStore
{
    private readonly ConcurrentDictionary<string, StoredReport> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _fileLock = new();
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private static readonly JsonSerializerOptions Compact = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public ReportStore(IOptionsMonitor<P2PSettings> p2p) => _p2p = p2p;

    public string RecordFile => Path.Combine(_p2p.CurrentValue.DataStoragePath ?? "./Module_Data/P2P", "swarm_monitor", "reports.jsonl");

    public void Add(NodeStatus status, string via)
    {
        if (string.IsNullOrEmpty(status.NodeId)) return;
        var now = DateTime.UtcNow;
        // A late (queued) report must not replace a newer one
        _latest.AddOrUpdate(status.NodeId,
            _ => new StoredReport { NodeId = status.NodeId, Via = via, ReceivedUtc = now, Status = status },
            (_, old) => old.Status.RealUtc > status.RealUtc ? old : new StoredReport { NodeId = status.NodeId, Via = via, ReceivedUtc = now, Status = status });

        var line = new ReportLine
        {
            Rt = status.RealUtc, Ht = status.HistoryUtc, N = status.NodeId, Via = via, Kd = status.KeyDay, L = status.Links.Count,
            B = status.Consensus.Busy, Held = status.Consensus.Held, Known = status.Consensus.Known, Fin = status.Consensus.LastFinishDay,
            R = status.Ratings, P = status.PenaltiesToday, W = status.WarningsTotal,
        };
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecordFile)!);
                File.AppendAllText(RecordFile, JsonSerializer.Serialize(line, Compact) + "\n");
            }
        }
        catch { }
    }

    public List<StoredReport> Latest() => _latest.Values.OrderBy(r => r.NodeId, StringComparer.Ordinal).ToList();

    /// <summary>
    /// For the chart: per history-time bucket, how the others rate each node (median of the latest rating each
    /// observer gave it up to then). Buckets of <paramref name="bucketMinutes"/> history minutes.
    /// </summary>
    public object History(int bucketMinutes)
    {
        var lines = new List<ReportLine>();
        try
        {
            if (File.Exists(RecordFile))
            {
                using var fs = new FileStream(RecordFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs);
                string? l;
                while ((l = reader.ReadLine()) != null)
                    if (l.Length > 0) try { var x = JsonSerializer.Deserialize<ReportLine>(l); if (x != null) lines.Add(x); } catch { }
            }
        }
        catch { }
        lines.Sort((a, b) => a.Ht.CompareTo(b.Ht));
        if (bucketMinutes < 1) bucketMinutes = 60;

        var opinion = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);   // observer -> node -> rating
        var nodes = new SortedSet<string>(StringComparer.Ordinal);
        var points = new List<object>();
        DateTime? bucket = null;

        void Flush(DateTime at)
        {
            var seen = new Dictionary<string, double>();
            foreach (var n in nodes)
            {
                var vals = opinion.Where(o => !o.Key.Equals(n, StringComparison.OrdinalIgnoreCase) && o.Value.ContainsKey(n)).Select(o => o.Value[n]).OrderBy(v => v).ToList();
                if (vals.Count == 0) continue;
                seen[n] = Math.Round(vals.Count % 2 == 1 ? vals[vals.Count / 2] : (vals[vals.Count / 2 - 1] + vals[vals.Count / 2]) / 2, 1);
            }
            points.Add(new { t = at, seen });
        }

        foreach (var x in lines)
        {
            var b = new DateTime(x.Ht.Ticks - x.Ht.Ticks % TimeSpan.FromMinutes(bucketMinutes).Ticks, DateTimeKind.Utc);
            if (bucket != null && b != bucket) Flush(bucket.Value);
            bucket = b;
            nodes.Add(x.N);
            foreach (var k in x.R.Keys) nodes.Add(k);
            opinion[x.N] = x.R;
        }
        if (bucket != null) Flush(bucket.Value);
        return new { nodes, points, reports = lines.Count, file = RecordFile };
    }
}
