using System.Text.Json;

using Microsoft.Extensions.Options;

using P2PModule;
using P2PModule.Configuration;
using P2PModule.Services.Connection;
using P2PModule.Services.Maintenance;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PSwarmMonitorPlugin.Services;

public class ConsensusStatus
{
    public bool Busy { get; set; }
    public string? SessionDay { get; set; }
    public string? Initiator { get; set; }
    public int? Held { get; set; }
    public int? Known { get; set; }
    public string? LastFinishDay { get; set; }
    public string? LastFinishReason { get; set; }
    public DateTime? LastFinishRealUtc { get; set; }
}

/// <summary>One node's opinion of another (subjective logic): b + d + u = 1, rating = 100(b - d), evidence r / s.</summary>
public class OpinionInfo
{
    public double R { get; set; }     // rating -100..100
    public double B { get; set; }     // belief
    public double D { get; set; }     // disbelief
    public double U { get; set; }     // uncertainty
    public double For { get; set; }   // positive evidence (raw)
    public double Against { get; set; }
    /// <summary>Why it is down: our own reasons and those other nodes signed into their bundles (newest first, a few).</summary>
    public List<ReasonInfo> Why { get; set; } = new();
}

public class ReasonInfo
{
    public string By { get; set; } = string.Empty;   // who saw it
    public bool Own { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int Count { get; set; }
    public double Weight { get; set; }
    public string First { get; set; } = string.Empty;
    public string Last { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

/// <summary>What one node reports about itself.</summary>
public class NodeStatus
{
    public string NodeId { get; set; } = string.Empty;
    public DateTime RealUtc { get; set; }
    public DateTime HistoryUtc { get; set; }
    public double Speed { get; set; }
    public bool VirtualTime { get; set; }
    public string? KeyDay { get; set; }
    public List<string> Links { get; set; } = new();
    public ConsensusStatus Consensus { get; set; } = new();
    /// <summary>This node's rating of each node it knows (own evidence plus counted reports).</summary>
    public Dictionary<string, double> Ratings { get; set; } = new();
    /// <summary>The same opinions in full, for the graph viewer.</summary>
    public Dictionary<string, OpinionInfo> Opinions { get; set; } = new();
    /// <summary>Penalties this node recorded today from its own evidence, by kind.</summary>
    public Dictionary<string, int> PenaltiesToday { get; set; } = new();
    public long WarningsTotal { get; set; }
    public List<WarningLine> Warnings { get; set; } = new();
}

/// <summary>Builds this node's status from the P2P services and its own journals.</summary>
public class NodeStatusBuilder
{
    private readonly INodeIdentityService _identity;
    private readonly IPeerTracker _peers;
    private readonly IRatingService _rating;
    private readonly IConsensusSessionManager _sessions;
    private readonly IPeerConnectionManager _connections;
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly IOptionsMonitor<MonitorSettings> _settings;
    private readonly RecentWarnings _warnings;

    public NodeStatusBuilder(INodeIdentityService identity, IPeerTracker peers, IRatingService rating, IConsensusSessionManager sessions,
        IPeerConnectionManager connections, IOptionsMonitor<P2PSettings> p2p, IOptionsMonitor<MonitorSettings> settings, RecentWarnings warnings)
    {
        _identity = identity; _peers = peers; _rating = rating; _sessions = sessions; _connections = connections;
        _p2p = p2p; _settings = settings; _warnings = warnings;
    }

    private string DataDir => _p2p.CurrentValue.DataStoragePath ?? "./Module_Data/P2P";

    public NodeStatus Build()
    {
        var s = new NodeStatus
        {
            NodeId = _identity.NodeId,
            RealUtc = DateTime.UtcNow,
            HistoryUtc = P2PTime.UtcNow,
            Speed = P2PTime.Speed,
            VirtualTime = P2PTime.IsVirtual,
            WarningsTotal = Interlocked.Read(ref _warnings.Total),
            Warnings = _warnings.Latest(Math.Max(0, _settings.CurrentValue.Warnings)),
        };
        try { s.KeyDay = _identity.GetRecentDayKeys(1).FirstOrDefault(); } catch { }
        try
        {
            s.Links = _connections.GetActiveConnections().Select(c => c.NodeId).Where(id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
        catch { }
        try
        {
            foreach (var n in _peers.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
            {
                string? id = n?.Identity?.NodeId;
                if (string.IsNullOrEmpty(id) || id.Equals(s.NodeId, StringComparison.OrdinalIgnoreCase)) continue;
                var o = _rating.GetOpinion(id);
                s.Ratings[id] = Math.Round(o.Rating, 1);
                s.Opinions[id] = new OpinionInfo
                {
                    R = Math.Round(o.Rating, 1), B = Math.Round(o.Belief, 3), D = Math.Round(o.Disbelief, 3), U = Math.Round(o.Uncertainty, 3),
                    For = Math.Round(o.For, 2), Against = Math.Round(o.Against, 2),
                    Why = _rating.GetReasons(id).Take(6).Select(k => new ReasonInfo
                    {
                        By = k.Reporter, Own = k.Own, Kind = k.Reason.Kind, Count = k.Reason.Count, Weight = k.Reason.Weight,
                        First = k.Reason.First, Last = k.Reason.Last, Text = k.Reason.Text,
                    }).ToList(),
                };
            }
        }
        catch { }
        try
        {
            s.Consensus.Busy = _sessions.IsBusy();
            var session = _sessions.GetActiveSession();
            if (session != null) { s.Consensus.SessionDay = session.TargetSyncDate; s.Consensus.Initiator = session.InitiatorNodeId; }
        }
        catch { }
        ReadConsensusEvents(s.Consensus);
        s.PenaltiesToday = ReadPenaltiesToday();
        return s;
    }

    /// <summary>The last progress and finish of the consensus event log (its tail only).</summary>
    private void ReadConsensusEvents(ConsensusStatus c)
    {
        foreach (var line in Tail(Path.Combine(DataDir, "consensus_events.jsonl"), 64 * 1024))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                string ev = e.TryGetProperty("ev", out var v) ? v.GetString() ?? "" : "";
                if (ev == "progress")
                {
                    if (e.TryGetProperty("held", out var h) && h.TryGetInt32(out var hi)) c.Held = hi;
                    if (e.TryGetProperty("known", out var k) && k.TryGetInt32(out var ki)) c.Known = ki;
                }
                else if (ev == "finish")
                {
                    c.LastFinishDay = e.TryGetProperty("t", out var t) ? t.GetString()?[..10] : null;
                    c.LastFinishReason = e.TryGetProperty("reason", out var r) ? r.GetString() : null;
                    if (e.TryGetProperty("rt", out var rt) && DateTime.TryParse(rt.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var rtd))
                        c.LastFinishRealUtc = rtd;
                }
            }
            catch { }
        }
    }

    /// <summary>Today's own-evidence penalties by kind, from the rating journal (lines with Δs > 0 and no reporter).</summary>
    private Dictionary<string, int> ReadPenaltiesToday()
    {
        var result = new Dictionary<string, int>();
        string file = Path.Combine(DataDir, "rating_journal", "today.jsonl");
        try
        {
            if (!File.Exists(file)) return result;
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var e = doc.RootElement;
                    if (!e.TryGetProperty("ds", out var ds) || ds.GetDouble() <= 0) continue;
                    if (e.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(from.GetString())) continue;
                    string kind = e.TryGetProperty("kind", out var k) ? k.GetString() ?? "?" : "?";
                    result[kind] = result.TryGetValue(kind, out var n) ? n + 1 : 1;
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    private static IEnumerable<string> Tail(string file, int bytes)
    {
        if (!File.Exists(file)) yield break;
        string text;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - bytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs);
            text = reader.ReadToEnd();
            if (start > 0) { int nl = text.IndexOf('\n'); text = nl >= 0 ? text[(nl + 1)..] : string.Empty; }
        }
        catch { yield break; }
        foreach (var l in text.Split('\n')) if (l.Length > 0) yield return l.TrimEnd('\r');
    }
}
