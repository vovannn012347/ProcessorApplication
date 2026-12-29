namespace P2PSwarmMonitorPlugin.Services;

/// <summary>P2P:Plugins:SwarmMonitor</summary>
public class MonitorSettings
{
    /// <summary>Ask nodes the mesh cannot reach directly over HTTP at their advertised endpoint (loopback only).</summary>
    public bool HttpFallback { get; set; } = true;
    /// <summary>How long one gathering waits for a node over the mesh.</summary>
    public int RequestTimeoutSeconds { get; set; } = 5;
    /// <summary>A gathering is reused for this long (the page polls every few seconds).</summary>
    public int CacheSeconds { get; set; } = 3;
    /// <summary>Latest warnings each node reports.</summary>
    public int Warnings { get; set; } = 12;
}
