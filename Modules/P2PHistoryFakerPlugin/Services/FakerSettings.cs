namespace P2PHistoryFakerPlugin.Services;

/// <summary>P2P:Plugins:HistoryFaker (the same file for every swarm node; only Role / TimeSource differ, if at all).</summary>
public class FakerSettings
{
    public bool Enabled { get; set; }

    /// <summary>"Setter" (this node sets the history clock for the swarm) or "Receiver" (follows a setter).</summary>
    public string Role { get; set; } = "Receiver";
    /// <summary>Receiver: node id of the setter to follow; empty = follow any setter.</summary>
    public string? TimeSource { get; set; }
    /// <summary>Setter: node id that is the setter (lets every node share one settings file: the node with this id is the setter).</summary>
    public string? SetterNodeId { get; set; }

    /// <summary>A new value starts a new run (new start time); the same value continues the saved run after a restart.</summary>
    public string RunId { get; set; } = "run1";
    /// <summary>History time at the start of the run (UTC, ISO 8601); empty = the setter's real time when the run is created.
    /// Before the start, history runs at real speed up to this time, so keep it clear of the consensus window (not 00:00).</summary>
    public string? StartHistoryUtc { get; set; }
    /// <summary>Real seconds after the setter creates a run before history time starts moving (nodes connect meanwhile).</summary>
    public int StartDelaySeconds { get; set; } = 60;
    /// <summary>Setter: create the run held (history at real speed) and start it only on the Start command (History
    /// clock page button, or POST /p2p/history-faker/start from the same machine) - for swarms started in parts,
    /// e.g. on two machines.</summary>
    public bool WaitForStart { get; set; }
    /// <summary>History days the run lasts; then history time stops.</summary>
    public double Days { get; set; } = 14;

    /// <summary>History seconds per real second outside the consensus window (1440: a day in about a minute).</summary>
    public double FastSpeed { get; set; } = 1440;
    /// <summary>History seconds per real second in the consensus window, so the real consensus has real time to run.</summary>
    public double WindowSpeed { get; set; } = 6;
    /// <summary>Consensus window in history time: starts at this time of day (22:50) ...</summary>
    public string WindowStart { get; set; } = "22:50";
    /// <summary>... and lasts this long (75 min: to 00:05).</summary>
    public double WindowMinutes { get; set; } = 75;

    /// <summary>Clock parameters are re-sent to connected nodes this often (real seconds).</summary>
    public int BeaconSeconds { get; set; } = 5;

    public GeneratorSettings Generator { get; set; } = new();
}

/// <summary>Generated own history: this node's background observations of the nodes it knows, written as they "happen" in history time.</summary>
public class GeneratorSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Random seed (combined with the node id): the same seed gives the same generated history.</summary>
    public int Seed { get; set; } = 1;
    /// <summary>Passed handshakes per known node per history day (each is positive evidence, subject to the usual cooldown).</summary>
    public double HandshakesPerDay { get; set; } = 6;
    /// <summary>Chance per known node per history day of a minor protocol fault against an honest node (background noise).</summary>
    public double NoisePerNodePerDay { get; set; } = 0.02;
    /// <summary>At most this many known nodes get generated observations (the most recently seen ones).</summary>
    public int MaxNodes { get; set; } = 64;
    /// <summary>Generated suspicious behaviour of chosen nodes, as this node observes it.</summary>
    public List<SuspiciousNode> Suspicious { get; set; } = new();
}

public class SuspiciousNode
{
    public string NodeId { get; set; } = string.Empty;
    /// <summary>Misbehaviour, ChallengeFailed, Slander or Trapdoor.</summary>
    public string Kind { get; set; } = "Misbehaviour";
    /// <summary>Expected events per history day seen by each node that knows it.</summary>
    public double PerDay { get; set; } = 1;
    /// <summary>Only from this history day of the run on (0 = from the start).</summary>
    public double FromDay { get; set; }
    /// <summary>Until this history day of the run (0 = to the end).</summary>
    public double ToDay { get; set; }
}
