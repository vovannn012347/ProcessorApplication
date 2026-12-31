using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace P2PModule.Configuration;

public class P2PSettings
{
    public string EnforcedNodeIdentifier { get; set; } = String.Empty;
    // Node Identity & Topology
    /// <summary>
    /// endpoints
    /// </summary>
    public List<string> Endpoints { get; set; } = new();

    /// <summary>
    /// Also advertise the endpoints other modules provide at runtime (IEndpointProvider, e.g. the QR Access tunnel URL),
    /// after the static Endpoints above. The identity is re-announced whenever the list changes.
    /// </summary>
    public bool AutoAdvertiseEndpoints { get; set; } = true;
    /// <summary>
    /// "Tracker", possibly other roles
    /// </summary>
    public List<string> NodeRoles { get; set; } = new();

    public bool IsTemporarilyPromotedTracker { get; set; } = false;

    /// <summary>
    /// Ids of installed IConsensusChannel implementations this node actively advertises and
    /// participates in over the mesh (see Common.Interfaces.Consensus.IConsensusChannel).
    /// A module being installed only makes a channel AVAILABLE - it does not get advertised or
    /// synced until its ChannelId is explicitly added here. Empty by default: nothing is
    /// advertised until the user opts in, same as NodeRoles above.
    /// </summary>
    public List<string> AdvertisedConsensusChannels { get; set; } = new();

    // Core P2P Configuration
    public string DataStoragePath { get; set; } = "./Module_Data/P2P";
    public int StartupDelaySeconds { get; set; } = 15;
    public int TargetOutboundConnections { get; set; } = 3;
    /// <summary>Keep one extra outbound link to a random allowed node (not chosen by preference): against eclipse by
    /// well-rated colluders, and so we keep observing nodes outside our opinion group.</summary>
    public bool RandomOutboundSlot { get; set; } = true;
    //for seeding up the initial conenctions
    public List<string> SeedEndpoints { get; set; } = new();
    //nat punch servers
    public List<string> StunServers { get; set; } = new();


    // Connection & Liveness
    //public int ActiveNodeSecondsTimeSpan { get; set; } = 604800; // 7 days, in seconds
    public double KeepAlivePeriodMs { get; set; } = 3000;
    public int ActiveNodeSecondsBackupPeriod { get; set; } = 300; // 5 mins
    public int TopologyMaintenannceIntervalMs { get; set; } = 30000;

    public int HttpTimeoutSeconds { get; set; } = 10; //default timeout
    public int DefaultHandshakeTimeoutSeconds { get; set; } = 10;
    /// <summary>An incoming link set up through relayed signalling is closed if its handshake is not done this many
    /// seconds after it was opened (the name is kept so stored settings still apply).</summary>
    public int MaxRelayInactivitySeconds { get; set; } = 45;
    public int DefaultRequestTimeoutSeconds { get; set; } = 10;
    public int TimeSyncIntervalSeconds { get; set; } = 120;
}

public class StorageSettings
{
    public int PersistTimePeriodSeconds { get; set; } = 300;

    //amount of nodes persisted to disk on flush, anty-dos sybil attack
    public int MaxNewNodesDrip { get; set; } = 10;
    //how many past history days are retained in absolure epochs
    public int RetainedHistoryEpochsCount { get; set; } = 7;
    //minimum epochs of per-node history required to retain
    //so if node was not recently active - atleast two last epochs for that node are retained
    //used for history retaining, days after those are prunned after user request
    //also used for handshakes
    public int RetainedNodeHistoryEpochs { get; set; } = 2;
}

public class GossipSettings
{
    public int MaxNewNodesDrip { get; set; } = 10; //10 new nodes in 5 minutes, more = pay in rating
    public int NodeDripPenalty { get; set; } = 2; //rating payment
    public int GossipNodesSeconds { get; set; } = 300;

    public int FanoutTargetCount { get; set; } = 3;
    //amount of gossips in batch to create on update
    public int GossipInBatches { get; set; } = 10;

    public int GossipStaleAgeMs { get; set; } = 60000;
    public int SeenReportCacheTtlMinutes { get; set; } = 30;
}

/// <summary>
/// Evidence-based reputation (see RatingService). The numbers are tuning, not part of the method.
/// </summary>
public class RatingSettings
{
    /// <summary>W: prior weight of uncertainty. b = r/(N+W), d = s/(N+W), u = W/(N+W).</summary>
    public double UncertaintyWeight { get; set; } = 10;
    /// <summary>
    /// k: positive evidence counts as k·ln(1 + r/k), so repeated good events add less and less and a long record is
    /// needed for a high rating. Negative evidence is not damped. 0 = off (linear).
    /// </summary>
    public double PositiveEvidenceLogScale { get; set; } = 10;
    /// <summary>K: evidence against added by one self-checked cryptographic proof (forgery, equivocation, relayed signed request).</summary>
    public double TrapdoorWeight { get; set; } = 20;
    /// <summary>w: evidence against a node per unproven accusation, times our belief in the accuser.</summary>
    public double UnprovenAccusationWeight { get; set; } = 5;
    /// <summary>w_stake: evidence against the accuser per unproven accusation, times (0.5 + 0.5 u_accuser).</summary>
    public double AccuserStake { get; set; } = 1;
    // Evidence against per kind of problem (being online earns +1 per peer per day, so one problem must outweigh days)
    /// <summary>Double-blind challenge failed.</summary>
    public double ChallengeFailedWeight { get; set; } = 3;
    /// <summary>Served a delta whose signature fails against a key we know.</summary>
    public double BadDeltaWeight { get; set; } = 5;
    /// <summary>Accepted a merge and sent no records (from the second time).</summary>
    public double WithholdWeight { get; set; } = 2;
    /// <summary>
    /// Slander line, relative to how much the honest reporters disagree: a report is past the line on a node when it is
    /// further than max(SlanderThreshold, SlanderMadFactor x MAD) from the median of the other voters' reports on that
    /// node (rating scale -100..100). Tight when they agree (a quiet +-40 shift is caught), loose when they really differ.
    /// </summary>
    public double SlanderThreshold { get; set; } = 25;
    /// <summary>How many median absolute deviations of the other voters' reports the line is at least.</summary>
    public double SlanderMadFactor { get; set; } = 4;
    /// <summary>Evidence against a slanderer per lie: (distance from the median - line) / SlanderExcessScale, so a
    /// report just over the line costs ~0 and a +60 node reported at -96 (106 over the line) costs ~2.1.</summary>
    public double SlanderExcessScale { get; set; } = 50;
    /// <summary>How other nodes' reports combine: "average" (all reporters together count about one witness) or
    /// "cumulative" (each reporter adds its evidence - many reporters multiply it).</summary>
    public string ReportFusion { get; set; } = "average";
    /// <summary>Opinion agreement a = (agreed + P) / (agreed + disagreed + P): P = AgreementPrior (a node nobody compared yet is in our group, a = 1).</summary>
    public double AgreementPrior { get; set; } = 2;
    /// <summary>Decay of the agreement counts per day, so a group drifts back once its opinions converge with ours.</summary>
    public double AgreementDecayPerDay { get; set; } = 0.05;
    // Relay integrity probes (RelayIntegrityProbeService): hand a relay a signed nonce for a third node and check the
    // signed receipt. 0 turns probing off.
    /// <summary>Minutes between probe rounds (0 = off).</summary>
    public double RelayProbeMinutes { get; set; } = 0;
    /// <summary>Relays probed per round.</summary>
    public int RelayProbePerRound { get; set; } = 3;
    /// <summary>How many recent probes per relay are kept for the systematic-failure check.</summary>
    public int RelayProbeWindow { get; set; } = 5;
    /// <summary>Failures within the window that count as systematic (a withholding penalty).</summary>
    public int RelayProbeFailThreshold { get; set; } = 3;
    /// <summary>λ_r: decay of evidence for, per day.</summary>
    public double PositiveDecayPerDay { get; set; } = 0.02;
    /// <summary>λ_s: decay of evidence against, per day.</summary>
    public double NegativeDecayPerDay { get; set; } = 0.05;
    /// <summary>Decay of trapdoor evidence, per day (very slow).</summary>
    public double TrapdoorDecayPerDay { get; set; } = 0.002;
    /// <summary>Other nodes' reports older than this are ignored.</summary>
    public double ReportMaxAgeDays { get; set; } = 30;
    /// <summary>A passed handshake counts as evidence at most once per peer within this many minutes.</summary>
    public double PositiveEvidenceCooldownMinutes { get; set; } = 1440;
    /// <summary>
    /// Below this rating (-100..100) a node is on probation: no weight in consensus, links to it are closed, and to
    /// connect to us again it has to invest time - nobody is refused outright (only an admin blacklist does that).
    /// At or above it (0: a new node) it is accepted at once.
    /// </summary>
    public double ProbationThreshold { get; set; } = 0;
    /// <summary>Connection attempts required per 10 points below 0: at -100 with 5, a node has to come back 50 times.</summary>
    public double ProbationAttemptsPer10 { get; set; } = 5;
    /// <summary>Attempts closer together than this count once: the attempts above take at least attempts x this long.</summary>
    public double ProbationMinIntervalSeconds { get; set; } = 60;
    /// <summary>Counted attempts are forgotten when the node has not tried for this long (it has to start over).</summary>
    public double ProbationResetMinutes { get; set; } = 120;
    /// <summary>
    /// Trust in a reporter we have no evidence of our own on is derived along chains of signed reports
    /// (A trusts B, B's report on C, ...), discounted at every hop; at most this many hops.
    /// </summary>
    public int TrustChainMaxHops { get; set; } = 3;
    /// <summary>How often own evidence is exchanged with connected peers outside consensus (minutes, 0 = never).</summary>
    public double ReportExchangeMinutes { get; set; } = 10;
    /// <summary>Keep every change in the rating journal for all days (test bench). Otherwise only today in detail.</summary>
    public bool KeepFullJournal { get; set; } = false;
    /// <summary>
    /// Consensus runs beyond the scheduled one (daily window, 23:00 UTC) cost the node that started them this much
    /// indirect evidence against it, doubling with every extra run anybody started in the same epoch (window to window):
    /// 2, 4, 8, 16 … A group of nodes cannot spread the cost. A starter that would fall below the probation line by
    /// paying is refused, so only nodes with enough standing can start one at all. Nodes without a vote cannot start any.
    /// </summary>
    public double ExtraStartBasePrice { get; set; } = 2;
}