namespace P2PSwarmMonitorPlugin.Services;

/// <summary>P2P:Plugins:SwarmMonitor</summary>
public class MonitorSettings
{
    /// <summary>
    /// The node every node pushes its status to (over the mesh, relayed where there is no direct link). The collector
    /// keeps the latest report of each node for the page and appends every report to swarm_monitor/reports.jsonl.
    /// Empty: no pushing; the page then asks the nodes itself when opened.
    /// </summary>
    public string CollectorNodeId { get; set; } = string.Empty;
    /// <summary>
    /// The collector's address (host:port), used for the HTTP push while this node doesn't know the collector yet
    /// (a node learns of distant nodes only through gossip and consensus, so at start only the collector's neighbours
    /// can route to it). Stand: "localhost:6101". Empty: only the address the collector advertises, once known.
    /// </summary>
    public string CollectorEndpoint { get; set; } = string.Empty;
    /// <summary>How often (real seconds) each node pushes its status to the collector.</summary>
    public int PushIntervalSeconds { get; set; } = 10;
    /// <summary>Reports a node keeps while the collector is unreachable, sent once it is reachable again (oldest dropped).</summary>
    public int KeepPending { get; set; } = 30;
    /// <summary>Push to (or ask) nodes the mesh can't reach directly over HTTP at their advertised endpoint (loopback only).</summary>
    public bool HttpFallback { get; set; } = true;
    /// <summary>How long one mesh request waits.</summary>
    public int RequestTimeoutSeconds { get; set; } = 5;
    /// <summary>An on-demand gathering is reused for this long.</summary>
    public int CacheSeconds { get; set; } = 3;
    /// <summary>Latest warnings each node reports.</summary>
    public int Warnings { get; set; } = 12;
}
