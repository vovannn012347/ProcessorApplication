// [full-implementation]
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Infrastructure;
using P2PModule.Interfaces;
using P2PModule.Models;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PModule.Services.Maintenance;

public class ConsensusMergeOperation
{
    public string TargetDate { get; set; } = string.Empty;
    public string MergeDir { get; set; } = string.Empty;        // ConsensusCurrentMerge (finalized iteration results)
    public string IterDir { get; set; } = string.Empty;         // ConsensusCurrentIter (temporary uncommitted staging)
    public string BasePath { get; set; } = string.Empty;
    /// <summary>Discrepancies found while merging (kept after the workspace is gone; material for gossip).</summary>
    public string EvidenceDir { get; set; } = string.Empty;

    /// <summary>Which source reported which record of each node during this merge.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ConsensusObservationLedger Observations { get; } = new();

    /// <summary>
    /// One gate per staging workspace. Incoming swaps are staged on a background task while the
    /// workflow loop finalizes iterations, so every read/write of IterDir/MergeDir goes through this -
    /// otherwise Windows refuses File.Delete on a file another task still has open.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public async Task<IDisposable> LockAsync()
    {
        await Gate.WaitAsync();
        return new Releaser(Gate);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _gate;
        public Releaser(SemaphoreSlim gate) => _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}

/// <summary>
/// Executes atomic disk sharding, delta merges, staging directory isolation, and iteration rollbacks.
/// Incorporates Subjective Logic opinion discounting and fusion math (Belief + Disbelief + Uncertainty = 1.0).
/// Data Pipeline: Incoming Data -> IterDir (staging) -> MergeDir (milestone) -> ConsensusStore (final checkpoint).
/// </summary>
public interface IConsensusMergeEngine
{
    /// <summary>
    /// 1. Start Merge: Initializes staging workspace (IterDir, MergeDir) and loads initial weighted baseline records.
    /// </summary>
    /// <param name="workspaceRoot">Folder under consensus_merges: "active" for consensus sessions; the wake-up sync
    /// uses its own ("wakeup") so it never touches a running session's files.</param>
    Task<ConsensusMergeOperation> CreateStagingOperationAsync(string targetDateKey, string workspaceRoot = "active");

    /// <summary>
    /// 2. Stage Data: Ingests incoming remote nodes (PeerNodeTransferred) into IterDir as WeightedConsensusNode after cryptographic and Subjective Logic opinion fusion.
    /// </summary>
    /// <param name="senderOwnsReports">The records came straight from remoteNodeId (swap, pull), so the trust evidence in
    /// them is its own report. False for deltas: they may have been passed on by others, and the evidence in them is not signed.</param>
    Task<bool> StageIncomingNodeSetAsync(ConsensusMergeOperation operation, string remoteNodeId, List<PeerNodeTransferred> remoteNodes, bool senderOwnsReports = true);

    /// <summary>
    /// 3. End Iteration: Promotes staged files from IterDir into MergeDir (milestone checkpoint) and clears IterDir.
    /// </summary>
    Task FinalizeIterationAsync(ConsensusMergeOperation operation);

    /// <summary>
    /// 4. End Total Merge: Promotes remaining IterDir to MergeDir, flushes MergeDir into ConsensusStore, and purges staging space.
    /// </summary>
    Task FinalizeTotalMergeAsync(ConsensusMergeOperation operation);

    /// <summary>
    /// 5. Reset Iteration: Drops uncommitted IterDir files and restores state from last MergeDir milestone.
    /// </summary>
    Task ResetIterationMergeAsync(ConsensusMergeOperation operation);

    /// <summary>
    /// 6. Drop Merge: Completely purges the staging workspace (IterDir & MergeDir) without committing to ConsensusStore.
    /// </summary>
    Task AbortMergeOperationAsync(ConsensusMergeOperation operation);

    /// <summary>
    /// Hierarchical lookup: Resolves a peer by checking IterDir -> MergeDir -> ConsensusStore index.
    /// </summary>
    Task<PeerNodeHistoric?> GetNodeFromStagingHierarchyAsync(ConsensusMergeOperation operation, string nodeId);
}

/// <summary>
/// Executes file-first atomic staging, iteration reconciliation, Subjective Logic rating calculations,
/// and total consensus finalize routines without modifying ConsensusStore prior to full completion.
/// </summary>
public class ConsensusMergeEngine : IConsensusMergeEngine
{
    private readonly IConsensusStore _consensusStore;
    private readonly IPeerTracker _peerTracker;
    private readonly IRatingService _ratingService;
    private readonly IOptionsMonitor<P2PSettings> _p2pSettings;
    private readonly IOptionsMonitor<RatingSettings> _ratingSettings;
    private readonly ILogger<ConsensusMergeEngine> _logger;
    private readonly INodeIdentityService _identity;
    private const int SlanderSubjects = 3;

    public ConsensusMergeEngine(
        IConsensusStore consensusStore,
        IPeerTracker peerTracker,
        IRatingService ratingService,
        IOptionsMonitor<P2PSettings> p2pSettings,
        IOptionsMonitor<RatingSettings> ratingSettings,
        INodeIdentityService identity,
        ILogger<ConsensusMergeEngine> logger)
    {
        _identity = identity;
        _consensusStore = consensusStore;
        _peerTracker = peerTracker;
        _ratingService = ratingService;
        _p2pSettings = p2pSettings;
        _ratingSettings = ratingSettings;
        _logger = logger;
    }

    /// <summary>
    /// Scans the consensus staging directory and purges orphaned active merge 
    /// and delta workspaces leftover from previous crashed process runs.
    /// </summary>
    public Task CleanupOrphanedStagingWorkspacesAsync() => CleanupOrphanedStagingWorkspacesAsync("active");

    private async Task CleanupOrphanedStagingWorkspacesAsync(string workspaceRoot)
    {
        try
        {
            string basePath = _p2pSettings.CurrentValue.DataStoragePath ?? "./Module_Data/P2P";
            string activeMergesPath = Path.Combine(basePath, "consensus_merges", workspaceRoot);

            if (!Directory.Exists(activeMergesPath)) return;

            var subDirectories = Directory.GetDirectories(activeMergesPath);
            string todayKey = P2PTime.UtcNow.ToString("yyyy-MM-dd");

            foreach (var dir in subDirectories)
            {
                string dirName = Path.GetFileName(dir);

                // Option A: Delete all active workspace folders that don't match today's date
                // Option B: Delete any existing workspace for today if a previous instance crashed mid-run
                // A past day's workspace written to in the last minutes belongs to a session still finalizing at
                // the day boundary: leave it to that session.
                bool otherDay = !string.Equals(dirName, todayKey, StringComparison.OrdinalIgnoreCase);
                if ((otherDay && !IsRecentlyWritten(dir)) || IsStaleWorkspace(dir))
                {
                    _logger.LogWarning("[Consensus Cleanup] Found orphaned staging workspace at {Dir}. Purging...", dir);
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Consensus Cleanup] Exception encountered during startup workspace sweep.");
        }

        await Task.CompletedTask;
    }
    private static bool IsRecentlyWritten(string dirPath)
    {
        try
        {
            var last = Directory.GetLastWriteTimeUtc(dirPath);
            foreach (var sub in Directory.GetDirectories(dirPath))
            {
                var t = Directory.GetLastWriteTimeUtc(sub);
                if (t > last) last = t;
            }
            return DateTime.UtcNow - last < TimeSpan.FromMinutes(10);
        }
        catch { return true; }
    }

    private bool IsStaleWorkspace(string dirPath)
    {
        // A workspace is considered stale if its last write time is older than 2 hours
        var lastWrite = Directory.GetLastWriteTimeUtc(dirPath);
        return (DateTime.UtcNow - lastWrite) > TimeSpan.FromHours(2);
    }

    /// <summary>
    /// 1. Start Merge: Initializes staging workspace (IterDir, MergeDir) for a target date bucket
    /// and populates MergeDir with current baseline WeightedConsensusNode records from PeerTracker / ConsensusStore.
    /// </summary>
    public async Task<ConsensusMergeOperation> CreateStagingOperationAsync(string targetDateKey, string workspaceRoot = "active")
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) workspaceRoot = "active";
        await CleanupOrphanedStagingWorkspacesAsync(workspaceRoot);

        if (string.IsNullOrWhiteSpace(targetDateKey))
        {
            targetDateKey = P2PTime.UtcNow.ToString("yyyy-MM-dd");
        }

        string basePath = _p2pSettings.CurrentValue.DataStoragePath ?? "./Module_Data/P2P";
        string baseMergeDir = Path.Combine(basePath, "consensus_merges", workspaceRoot, targetDateKey);
        // Outside "active" only one operation runs at a time: start it clean
        if (workspaceRoot != "active" && Directory.Exists(baseMergeDir))
        {
            try { Directory.Delete(baseMergeDir, recursive: true); } catch { }
        }

        var operation = new ConsensusMergeOperation
        {
            TargetDate = targetDateKey,
            BasePath = baseMergeDir,
            EvidenceDir = Path.Combine(basePath, "consensus_evidence", targetDateKey),
            IterDir = Path.Combine(baseMergeDir, "iter"),
            MergeDir = Path.Combine(baseMergeDir, "merge")
        };

        try
        {
            Directory.CreateDirectory(operation.IterDir);
            Directory.CreateDirectory(operation.MergeDir);

            // Seed MergeDir with active runtime peers as initial baseline milestone state
            var activePeers = _peerTracker.GetLastSeenNodes(PeerTracker.DefaultNodeComparer);
            var jsonOptions = new JsonSerializerOptions { WriteIndented = true };

            foreach (var peer in activePeers)
            {
                if (peer?.Identity?.NodeId != null)
                {
                    var weighted = CreateWeightedNodeFromPeer(peer);
                    string filePath = Path.Combine(operation.MergeDir, $"{peer.Identity.NodeId}.json");
                    string json = JsonSerializer.Serialize(weighted, jsonOptions);
                    await File.WriteAllTextAsync(filePath, json);
                }
            }

            _logger.LogInformation("[Consensus Engine] Staging workspace initialized for date {Date} at {Path}", targetDateKey, baseMergeDir);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Consensus Engine] Failed to create staging directories for date {Date}", targetDateKey);
            throw;
        }

        return operation;
    }

    /// <summary>
    /// 2. Stage Data: Ingests incoming remote transferred nodes (PeerNodeTransferred) directly into IterDir as WeightedConsensusNode.
    /// Performs cryptographic verification and applies Subjective Logic opinion discounting/fusion math based on the witness sender's trust score.
    /// </summary>
    public async Task<bool> StageIncomingNodeSetAsync(
        ConsensusMergeOperation operation,
        string remoteNodeId,
        List<PeerNodeTransferred> remoteNodes,
        bool senderOwnsReports = true)
    {
        if (operation == null || remoteNodes == null || remoteNodes.Count == 0)
        {
            return false;
        }

        using var gate = await operation.LockAsync();

        if (!Directory.Exists(operation.IterDir))
        {
            // The session finished (workspace deleted) while this set was on its way
            _logger.LogDebug("[Consensus Engine] Staging workspace for {Date} is gone; dropping {Count} late node(s) from {RemoteNodeId}.",
                operation.TargetDate, remoteNodes.Count, remoteNodeId);
            return false;
        }

        _logger.LogInformation("[Consensus Engine] Staging incoming node set from {RemoteNodeId} into IterDir. Count: {Count}.",
            remoteNodeId, remoteNodes.Count);

        // The sender's standing comes from the rating service (own evidence + discounted reports), not from records
        WeightedConsensusNode? senderNode = await GetWeightedNodeFromStagingHierarchyAsync(operation, remoteNodeId);

        int stagedCount = 0;
        int rejectedCount = 0;
        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };

        foreach (var remoteNode in remoteNodes)
        {
            if (remoteNode?.Identity == null || string.IsNullOrEmpty(remoteNode.Identity.NodeId))
            {
                rejectedCount++;
                continue;
            }

            string nodeId = remoteNode.Identity.NodeId;
            byte[] nodeHash = remoteNode.Identity.GetNodeDataHash();

            // 1. Verify internal self-signature on the remote node identity
            bool isSelfSignatureValid = remoteNode.Identity.PublicVerifyKey != null &&
                                        remoteNode.Identity.Signature != null &&
                                        remoteNode.Identity.Signature.Length > 0 &&
                                        P2PCrypto.TestSignature(nodeHash, remoteNode.Identity.PublicVerifyKey, remoteNode.Identity.Signature);

            if (!isSelfSignatureValid)
            {
                _logger.LogWarning("[Consensus Engine] Rejecting node {NodeId} - Self-signature verification failed.", nodeId);

                // Honest nodes check records before passing them on: relaying a broken one is (mild) misbehaviour
                _ratingService.Record(remoteNodeId, TrustEvent.Misbehaviour, $"relayed a record of {nodeId} whose self-signature fails", 0.5);
                if (senderNode != null) RefreshStagedOpinion(senderNode, operation);
                rejectedCount++;
                continue;
            }

            // 2. Check cryptographic lineage against local history
            bool isLineageVerified = VerifyHistoricalSignatures(remoteNode, nodeHash, nodeId);

            // 2a. Trust scores are opinions, not signed facts: one source far from what the others report, on
            // several different nodes, is slander (or ballot stuffing). Settled by comparison, local evidence only.
            // Only the sender's OWN evidence is an opinion of its own (one step); a record without any says nothing
            // A source already caught slandering this session: its reports are not taken in at all
            bool hasReport = senderOwnsReports && !string.IsNullOrEmpty(remoteNodeId) &&
                             remoteNode.OwnFor + remoteNode.OwnAgainst + remoteNode.OwnTrap > 0.001 &&
                             !operation.Observations.IsFlagged(remoteNodeId);
            if (hasReport)
                _ratingService.RecordReport(remoteNodeId, nodeId, remoteNode.OwnFor, remoteNode.OwnAgainst, remoteNode.OwnTrap, "consensus");
            double reportedRating = hasReport ? ReportRating(remoteNode) : 0;
            if (hasReport && operation.Observations.MarkSeeded(nodeId)) SeedBundleReports(operation, nodeId);
            var rcfg = _ratingSettings.CurrentValue;
            double? ownRating = null;
            if (hasReport)
            {
                var own = _ratingService.GetOwnEvidence(nodeId);
                if (own.For + own.Against >= 1) ownRating = _ratingService.GetOpinion(nodeId, includeReports: false).Rating;
            }
            foreach (var f in hasReport
                         ? operation.Observations.ObserveTrust(nodeId, remoteNodeId, reportedRating, _ratingService.MayVote(remoteNodeId), ownRating, Math.Max(1, rcfg.SlanderThreshold), rcfg.SlanderMadFactor)
                         : new List<ConsensusObservationLedger.SlanderFinding>())
            {
                string src = f.Source; int subjects = f.Subjects;
                // Every slanderer is separated (agreement, report drop); only one whose word counts (may vote) and so
                // could have moved ratings also gets evidence against. A newcomer's divergent opinions harmed nobody.
                double weight = f.SourceVotes ? f.Excess / Math.Max(1, rcfg.SlanderExcessScale) : 0;
                if (f.NewlyFlagged)
                {
                    int dropped = _ratingService.DropReportsFrom(src, "source caught slandering");
                    _logger.LogWarning("[Consensus Engine] {Source} reports trust scores far from the other voters' median on {Subjects} nodes (e.g. {NodeId}: {Value} vs median {Median}). Penalty {Weight:F2} evidence against{NoVote}; its reports on {Dropped} node(s) dropped, the rest of this session ignored; agreement now {Agreement:F2}.",
                        src, subjects, nodeId, f.Value, f.Median, weight, f.SourceVotes ? "" : " (no vote right: separated only)", dropped, _ratingService.GetAgreement(src));
                }
                else
                    _logger.LogInformation("[Consensus Engine] {Source} (flagged slanderer) lied again on {NodeId}: {Value} vs median {Median}. Penalty {Weight:F2}.",
                        src, nodeId, f.Value, f.Median, weight);
                if (weight < 0.01) continue;   // non-voter: separated only (its reports are dropped above)
                _ratingService.Record(src, TrustEvent.Slander, $"trust reports far from the other voters' median on {subjects} nodes", weight);
                if (!f.NewlyFlagged) continue;
                var srcNode = await GetWeightedNodeFromStagingHierarchyAsync(operation, src);
                if (srcNode?.NodeData?.Identity != null && !string.IsNullOrEmpty(srcNode.NodeData.Identity.NodeId))
                    RefreshStagedOpinion(srcNode, operation);
                ConsensusEvidenceStore.Write(operation.EvidenceDir, new ConsensusEvidence
                {
                    Kind = "slander",
                    SubjectNodeId = src,
                    ConsensusDate = operation.TargetDate,
                    DetectedByNodeId = _identity.NodeId,
                    Reason = $"Trust scores (from the reporter's own evidence) far from the median of the other voters (more than max({rcfg.SlanderThreshold:F0}, {rcfg.SlanderMadFactor:0.#} x MAD), past the independent comparators' median too) and not backed by our own evidence, on {subjects} different nodes and at least 30 % of those comparable (opinions, not signed: local evidence). Penalty {weight:F2}; its reports dropped.",
                    Details = new { example = nodeId, value = f.Value, median = f.Median, excess = f.Excess },
                    PenalizedNodeIds = new List<string> { src },
                }, _logger);
            }

            // One report on a node we know first-hand that contradicts both our view and the other voters: not taken in
            if (hasReport && ownRating.HasValue && !operation.Observations.IsFlagged(remoteNodeId) &&
                operation.Observations.ContradictsOwnAndMedian(nodeId, remoteNodeId, Math.Max(1, rcfg.SlanderThreshold), rcfg.SlanderMadFactor))
            {
                _ratingService.DropReport(remoteNodeId, nodeId, "contradicts our own evidence and the other voters");
                _logger.LogInformation("[Consensus Engine] Report of {Source} on {NodeId} ({Value:F0}) contradicts our own rating ({Own:F0}) and the other voters; not taken in.",
                    remoteNodeId, nodeId, reportedRating, ownRating.Value);
            }

            // Each judged comparison moves the source's opinion agreement (its social group), not its rating
            foreach (var (judgedSource, agreed) in operation.Observations.DrainJudgements())
                _ratingService.RecordAgreement(judgedSource, agreed);

            // 2b. A node we did not know is taken in; one source alone leaves it doubtful (the fusion below firms
            // it up per independent source). Penalties only come from records that contradict each other.
            var seen = operation.Observations.Observe(nodeId, remoteNode.Identity, nodeHash, remoteNodeId, isLineageVerified);
            bool takeThisIdentity = false;

            if (seen.Conflict == ObservationConflict.Equivocation)
            {
                await HandleEquivocationAsync(operation, nodeId, seen);
                rejectedCount++;
                continue;
            }

            if (seen.Conflict == ObservationConflict.ContestedKey)
            {
                var leadingKey = await HandleContestedKeyAsync(operation, nodeId, seen);
                if (leadingKey == null || !leadingKey.AsSpan().SequenceEqual(seen.Version.Identity.PublicVerifyKey))
                {
                    // Not on the key we go with (or still a tie): kept as evidence only
                    rejectedCount++;
                    continue;
                }
                // On the leading key. If what we hold now is on another key it is replaced whatever its time; between
                // records on the same key the newer one wins as usual (checked below).
                var held = await GetWeightedNodeFromStagingHierarchyAsync(operation, nodeId);
                var heldKey = held?.NodeData?.Identity?.PublicVerifyKey;
                takeThisIdentity = heldKey == null || !heldKey.AsSpan().SequenceEqual(leadingKey);
                if (!takeThisIdentity && !seen.NewSource) continue;
            }
            else if (!seen.NewSource)
            {
                // The same source repeating the same record is not a second opinion
                continue;
            }

            // 3. Resolve existing weighted node record from current staging hierarchy
            var existingWeighted = await GetWeightedNodeFromStagingHierarchyAsync(operation, nodeId);

            WeightedConsensusNode targetWeighted;

            if (existingWeighted?.NodeData?.Identity != null)
            {
                // Drop stale or replayed updates
                if (!takeThisIdentity && remoteNode.Identity.SignatureTime < existingWeighted.NodeData.Identity.SignatureTime)
                {
                    continue;
                }

                targetWeighted = existingWeighted;

                if (takeThisIdentity || remoteNode.Identity.SignatureTime > targetWeighted.NodeData.Identity.SignatureTime)
                {
                    targetWeighted.NodeData.Identity = remoteNode.Identity;
                }

                targetWeighted.NodeData.IsVerified = isLineageVerified || targetWeighted.NodeData.IsVerified;
            }
            else
            {
                targetWeighted = new WeightedConsensusNode
                {
                    NodeData = new PeerNodeHistoric(remoteNode)
                    {
                        IsVerified = isLineageVerified
                    },
                    Belief = 0.5,
                    Disbelief = 0.0,
                    Uncertainty = 0.5
                };
            }

            if (!string.IsNullOrEmpty(remoteNodeId))
            {
                targetWeighted.NodeData.LastSeenByNodeId.Add(remoteNodeId);
            }

            // 4. The record carries our current opinion of the node (the sender's report was recorded above)
            SetOpinion(targetWeighted);

            // 5. Persist historic record exclusively to IterDir (iteration staging)
            try
            {
                string filePath = Path.Combine(operation.IterDir, $"{nodeId}.json");
                string json = JsonSerializer.Serialize(targetWeighted, jsonOptions);
                await File.WriteAllTextAsync(filePath, json);
                stagedCount++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Consensus Engine] Error writing staged file for node {NodeId} in IterDir.", nodeId);
                rejectedCount++;
            }
        }

        _logger.LogInformation("[Consensus Engine] Staging complete. Staged into IterDir: {Staged}, Rejected: {Rejected}.",
            stagedCount, rejectedCount);

        return stagedCount > 0;
    }

    /// <summary>
    /// 3. End Iteration: Promotes staged files from IterDir into MergeDir (milestone checkpoint) and clears IterDir.
    /// </summary>
    public async Task FinalizeIterationAsync(ConsensusMergeOperation operation)
    {
        if (operation == null) return;

        using var gate = await operation.LockAsync();
        await FinalizeIterationCoreAsync(operation);
    }

    private async Task FinalizeIterationCoreAsync(ConsensusMergeOperation operation)
    {
        _logger.LogInformation("[Consensus Engine] Finalizing iteration. Promoting IterDir -> MergeDir milestone for date {Date}.", operation.TargetDate);

        try
        {
            if (Directory.Exists(operation.IterDir))
            {
                foreach (var iterFile in Directory.GetFiles(operation.IterDir))
                {
                    string fileName = Path.GetFileName(iterFile);
                    string mergeFile = Path.Combine(operation.MergeDir, fileName);

                    // Overwrite iteration changes into MergeDir milestone checkpoint
                    await RetryIoAsync(() => File.Copy(iterFile, mergeFile, overwrite: true));
                    await RetryIoAsync(() => File.Delete(iterFile)); // Clear IterDir staging
                }
            }

            operation.Observations.CommitIteration();
            _logger.LogInformation("[Consensus Engine] Iteration milestone successfully updated in MergeDir for date {Date}.", operation.TargetDate);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Consensus Engine] Exception during iteration finalize (IterDir -> MergeDir) for date {Date}.", operation.TargetDate);
            throw;
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// 4. End Total Merge: Flushes remaining IterDir into MergeDir, commits MergeDir into ConsensusStore 
    /// (the final checkpoint), and purges temporary staging directories.
    /// </summary>
    public async Task FinalizeTotalMergeAsync(ConsensusMergeOperation operation)
    {
        if (operation == null) return;

        _logger.LogInformation("[Consensus Engine] Finalizing total consensus merge for date {Date}. Committing MergeDir to ConsensusStore.", operation.TargetDate);

        using var gate = await operation.LockAsync();

        try
        {
            // Promote any remaining uncommitted iteration files to the milestone directory
            await FinalizeIterationCoreAsync(operation);

            // Read all validated milestone files from MergeDir and write to ConsensusStore
            if (Directory.Exists(operation.MergeDir))
            {
                foreach (var mergeFile in Directory.GetFiles(operation.MergeDir))
                {
                    string nodeId = Path.GetFileNameWithoutExtension(mergeFile);
                    string json = await File.ReadAllTextAsync(mergeFile);

                    // Unpack WeightedConsensusNode or fallback PeerNodeHistoric
                    PeerNodeHistoric? peerToStore = null;
                    peerToStore = ConsensusNodeJson.ReadHistoric(json);

                    if (peerToStore != null && !string.IsNullOrEmpty(nodeId))
                    {
                        _consensusStore.UpdateHistoricalPeer(operation.TargetDate, nodeId, peerToStore);
                        await _peerTracker.UpdatePeerAsync(peerToStore.Identity);
                    }
                }
            }

            // The day is committed: IsOutdated() is false for it from now on
            _consensusStore.MarkDayCompleted(operation.TargetDate);

            var (single, corroborated) = operation.Observations.Summary();
            if (single + corroborated > 0)
                _logger.LogInformation("[Consensus Engine] Records received this merge: {Corroborated} node(s) confirmed by several sources, {Single} by one source only (taken in, still doubted until another source confirms).",
                    corroborated, single);

            // Purge staging workspaces (IterDir & MergeDir)
            if (Directory.Exists(operation.BasePath))
            {
                Directory.Delete(operation.BasePath, recursive: true);
            }

            _logger.LogInformation("[Consensus Engine] Total consensus merge finalized and committed to ConsensusStore for date {Date}.", operation.TargetDate);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Consensus Engine] Exception during total merge finalize for date {Date}.", operation.TargetDate);
            throw;
        }
    }

    /// <summary>
    /// 5. Reset Iteration: Drops uncommitted IterDir files and restores files from the MergeDir milestone.
    /// </summary>
    public async Task ResetIterationMergeAsync(ConsensusMergeOperation operation)
    {
        if (operation == null) return;

        using var gate = await operation.LockAsync();

        _logger.LogWarning("[Consensus Engine] Iteration rollback triggered for date {Date}. Resetting IterDir to MergeDir milestone state.", operation.TargetDate);
        operation.Observations.RollbackIteration();   // what this iteration was told is undone with it

        try
        {
            // Clear current uncommitted iteration files
            if (Directory.Exists(operation.IterDir))
            {
                foreach (var file in Directory.GetFiles(operation.IterDir))
                {
                    File.Delete(file);
                }
            }

            // Restore state from last milestone checkpoint in MergeDir back to IterDir
            if (Directory.Exists(operation.MergeDir) && Directory.Exists(operation.IterDir))
            {
                foreach (var file in Directory.GetFiles(operation.MergeDir))
                {
                    string fileName = Path.GetFileName(file);
                    File.Copy(file, Path.Combine(operation.IterDir, fileName), overwrite: true);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Consensus Engine] Exception encountered during iteration rollback procedure for date {Date}.", operation.TargetDate);
        }
    }

    /// <summary>
    /// 6. Drop Merge: Completely purges the staging workspace (IterDir & MergeDir) without modifying ConsensusStore.
    /// </summary>
    public async Task AbortMergeOperationAsync(ConsensusMergeOperation operation)
    {
        if (operation == null) return;

        using var gate = await operation.LockAsync();

        _logger.LogWarning("[Consensus Engine] Aborting consensus merge operation for date {Date}. Purging staging workspace.", operation.TargetDate);

        try
        {
            if (Directory.Exists(operation.BasePath))
            {
                Directory.Delete(operation.BasePath, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Consensus Engine] Exception during abort merge operation for date {Date}.", operation.TargetDate);
        }
    }

    /// <summary>A virus scanner or indexer can hold a freshly written file for a moment on Windows.</summary>
    private static async Task RetryIoAsync(Action action, int attempts = 5)
    {
        for (int i = 1; ; i++)
        {
            try { action(); return; }
            catch (IOException) when (i < attempts) { await Task.Delay(50 * i); }
        }
    }

    /// <summary>
    /// Hierarchical lookup order: IterDir -> MergeDir -> ConsensusStore.
    /// Returns the unwrapped PeerNodeHistoric view.
    /// </summary>
    public async Task<PeerNodeHistoric?> GetNodeFromStagingHierarchyAsync(ConsensusMergeOperation operation, string nodeId)
    {
        if (operation == null) return null;
        using var gate = await operation.LockAsync();
        var weighted = await GetWeightedNodeFromStagingHierarchyAsync(operation, nodeId);
        return weighted?.NodeData;
    }

    /// <summary>
    /// Resolves the raw WeightedConsensusNode envelope across IterDir -> MergeDir -> ConsensusStore.
    /// </summary>
    private async Task<WeightedConsensusNode?> GetWeightedNodeFromStagingHierarchyAsync(ConsensusMergeOperation operation, string nodeId)
    {
        if (operation == null || string.IsNullOrEmpty(nodeId)) return null;

        // 1. Check current iteration directory (IterDir)
        if (Directory.Exists(operation.IterDir))
        {
            string iterPath = Path.Combine(operation.IterDir, $"{nodeId}.json");
            if (File.Exists(iterPath))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(iterPath);
                    var weighted = JsonSerializer.Deserialize<WeightedConsensusNode>(json);
                    if (weighted?.NodeData != null) return weighted;
                }
                catch { }
            }
        }

        // 2. Check milestone directory (MergeDir)
        if (Directory.Exists(operation.MergeDir))
        {
            string mergePath = Path.Combine(operation.MergeDir, $"{nodeId}.json");
            if (File.Exists(mergePath))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(mergePath);
                    var weighted = JsonSerializer.Deserialize<WeightedConsensusNode>(json);
                    if (weighted?.NodeData != null) return weighted;
                }
                catch { }
            }
        }

        // 3. Fallback to ConsensusStore master index
        var historic = _consensusStore.GetHistoricalPeer(operation.TargetDate, nodeId);
        if (historic != null)
        {
            return CreateWeightedNodeFromHistoric(historic);
        }

        return null;
    }

    /// <summary>A staged record with our current opinion of the node (rating service: own evidence + discounted reports).</summary>
    private WeightedConsensusNode CreateWeightedNodeFromPeer(PeerNodeHistoric peer)
    {
        var weighted = new WeightedConsensusNode { NodeData = peer };
        SetOpinion(weighted);
        return weighted;
    }

    private void SetOpinion(WeightedConsensusNode weighted)
    {
        string? id = weighted.NodeData?.Identity?.NodeId;
        var opinion = string.IsNullOrEmpty(id) ? default : _ratingService.GetOpinion(id);
        if (string.IsNullOrEmpty(id)) opinion = new TrustOpinion(0, 0, 1, 0, 0);
        weighted.Belief = opinion.Belief;
        weighted.Disbelief = opinion.Disbelief;
        weighted.Uncertainty = opinion.Uncertainty;
        if (weighted.NodeData != null) weighted.NodeData.TrustScore = Math.Round(opinion.Rating, 2);
    }

    /// <summary>Rating -100..100 of a sender's own evidence on a record (for comparing reporters).</summary>
    /// <summary>Signed bundle reports on a node, from origins that are not this session's sender, as independent
    /// comparators for the slander check (a surrounding majority of session partners cannot set the median alone).</summary>
    private void SeedBundleReports(ConsensusMergeOperation operation, string nodeId)
    {
        double w = Math.Max(0.01, _ratingSettings.CurrentValue.UncertaintyWeight);
        foreach (var b in _ratingService.GetBundles())
        {
            if (string.IsNullOrEmpty(b?.Origin) || b.Origin.Equals(nodeId, StringComparison.OrdinalIgnoreCase) ||
                b.Origin.Equals(_identity.NodeId, StringComparison.OrdinalIgnoreCase)) continue;
            var item = b.Items?.FirstOrDefault(i => i.NodeId.Equals(nodeId, StringComparison.OrdinalIgnoreCase));
            if (item == null) continue;
            double against = item.Against + item.Trap, n = item.For + against + w;
            operation.Observations.SeedIndependent(nodeId, b.Origin, 100.0 * (item.For - against) / n, _ratingService.MayVote(b.Origin));
        }
    }

    private double ReportRating(PeerNodeTransferred node)
    {
        double w = Math.Max(0.01, _ratingSettings.CurrentValue.UncertaintyWeight);
        double against = node.OwnAgainst + node.OwnTrap;
        double n = node.OwnFor + against + w;
        return 100.0 * (node.OwnFor - against) / n;
    }

    private WeightedConsensusNode CreateWeightedNodeFromHistoric(PeerNodeHistoric peer)
    {
        return CreateWeightedNodeFromPeer(peer);
    }

    /// <summary>
    /// The node's own key signed two different records for the same moment. Both records are self-signed, so this
    /// is proof against the node itself (not against whoever relayed them).
    /// </summary>
    private async Task HandleEquivocationAsync(ConsensusMergeOperation operation, string nodeId, ObservationResult seen)
    {
        var versions = new List<ObservedVersion> { seen.Version };
        versions.AddRange(seen.Rivals.Where(r => r.Identity.SignatureTime == seen.Version.Identity.SignatureTime));
        var penalized = new List<string>();

        if (operation.Observations.Settle($"equivocation|{nodeId}|{seen.Version.Identity.SignatureTime.Ticks}"))
        {
            _logger.LogWarning("[Consensus Engine] {NodeId} signed {Count} different records for the same time {Time:u} (reported by {Sources}). Penalizing {NodeId}; evidence kept.",
                nodeId, versions.Count, seen.Version.Identity.SignatureTime, string.Join(", ", versions.SelectMany(v => v.Sources).Distinct()), nodeId);

            // The two self-signed records are the proof: kept with the reason, so newcomers can check it themselves
            var pair = versions.Select(v => v.Identity).Take(2).ToList();
            if (pair.Count == 2 && TrustProof.VerifyEquivocation(nodeId, TrustProof.EquivocationProof(pair)))
                _ratingService.RecordProven(nodeId, TrustProof.Equivocation, "equivocation: its own key signed different records for the same time", TrustProof.EquivocationProof(pair));
            else
                _ratingService.Record(nodeId, TrustEvent.Trapdoor, "equivocation: its own key signed different records for the same time");
            var subject = await GetWeightedNodeFromStagingHierarchyAsync(operation, nodeId);
            if (subject?.NodeData?.Identity != null && !string.IsNullOrEmpty(subject.NodeData.Identity.NodeId))
                RefreshStagedOpinion(subject, operation);
            penalized.Add(nodeId);
        }

        ConsensusEvidenceStore.Write(operation.EvidenceDir, new ConsensusEvidence
        {
            Kind = "equivocation",
            SubjectNodeId = nodeId,
            ConsensusDate = operation.TargetDate,
            DetectedByNodeId = _identity.NodeId,
            Reason = "The same verify key signed different records with the same signature time.",
            Versions = versions.Select(ConsensusEvidenceStore.From).ToList(),
            PenalizedNodeIds = penalized.Count > 0 ? penalized : new List<string> { nodeId },
        }, _logger);
    }

    /// <summary>
    /// Different keys claim the same node for the same day. The record with lineage to an earlier day's key wins,
    /// otherwise the one more independent sources report; a tie decides nothing yet. Once decided, the sources
    /// that reported only the losing record get a small penalty (they may have relayed it in good faith).
    /// </summary>
    /// <summary>
    /// Several keys claim one node today. Decides which KEY we go with and returns it (null = a tie, undecided).
    /// Versions are grouped by key first: the same node re-signing its record (new endpoints, a later time) gives
    /// several versions on ONE key - those are not rivals, and the nodes that passed an older one on did nothing
    /// wrong. (They used to be penalized as "losers", and a tie between two versions of the true key left the
    /// forgery undecided.) A key linked to an earlier day's key wins; otherwise the key more distinct sources report.
    /// Penalty: only the node whose OWN key signed the losing record - the forger - and only when the leading key
    /// is proven by lineage. Without that proof a colluding majority could make the true key "lose" and get the real
    /// node punished; and the nodes that merely relayed a forged record cannot be told apart from honest relays.
    /// </summary>
    private async Task<byte[]?> HandleContestedKeyAsync(ConsensusMergeOperation operation, string nodeId, ObservationResult seen)
    {
        var all = new List<ObservedVersion> { seen.Version };
        all.AddRange(seen.Rivals);
        // One contender per key: lineage if any of its versions has it, sources = all of its versions' sources
        var byKey = new List<(byte[] Key, ObservedVersion Merged, List<ObservedVersion> Versions)>();
        foreach (var v in all)
        {
            var key = v.Identity.PublicVerifyKey;
            int i = byKey.FindIndex(g => g.Key.AsSpan().SequenceEqual(key));
            if (i < 0) byKey.Add((key, new ObservedVersion { Fingerprint = v.Fingerprint, Identity = v.Identity }, new List<ObservedVersion>()));
            var g = byKey[i < 0 ? byKey.Count - 1 : i];
            g.Versions.Add(v);
            g.Merged.LineageVerified |= v.LineageVerified;
            foreach (var s in v.Sources) g.Merged.Sources.Add(s);
        }
        var contenders = byKey.Select(g => g.Merged).ToList();

        var leader = operation.Observations.Leader(contenders, _ratingService.GetConsensusWeight);
        var leaderGroup = leader == null ? default : byKey.First(g => ReferenceEquals(g.Merged, leader));
        var penalized = new List<string>();

        if (leader != null && leader.LineageVerified)
        {
            foreach (var loser in byKey.Where(g => !ReferenceEquals(g.Merged, leader) && !g.Merged.LineageVerified))
            {
                foreach (var forger in operation.Observations.OwnersOfKey(loser.Key, nodeId))
                {
                    if (forger.Equals(_identity.NodeId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!operation.Observations.Settle($"forged|{nodeId}|{forger}")) continue;
                    _ratingService.Record(forger, TrustEvent.Trapdoor, $"its own key signed a forged record of {nodeId} (the true key is proven by lineage)");
                    var forgerNode = await GetWeightedNodeFromStagingHierarchyAsync(operation, forger);
                    if (forgerNode?.NodeData?.Identity != null) RefreshStagedOpinion(forgerNode, operation);
                    penalized.Add(forger);
                }
            }
        }

        string state = string.Join("|", contenders.Select(c => $"{c.Fingerprint}:{c.Sources.Count}").OrderBy(s => s)) + "|" + (leader?.Fingerprint ?? "tie");
        if (operation.Observations.Settle($"contested-log|{nodeId}|{state}"))
        {
            if (leader == null)
                _logger.LogWarning("[Consensus Engine] {NodeId} is claimed by {Count} different keys today and no record leads yet (reported by {Sources}). Keeping the first one; evidence kept.",
                    nodeId, contenders.Count, string.Join(", ", contenders.SelectMany(c => c.Sources).Distinct()));
            else
                _logger.LogWarning("[Consensus Engine] {NodeId} is claimed by {Count} different keys today. Going with the one reported by {Leaders}{Lineage}; penalized for the other: {Penalized}. Evidence kept.",
                    nodeId, contenders.Count, string.Join(", ", leader.Sources), leader.LineageVerified ? " (linked to an earlier key)" : string.Empty,
                    penalized.Count > 0 ? string.Join(", ", penalized) : "nobody new");
        }

        ConsensusEvidenceStore.Write(operation.EvidenceDir, new ConsensusEvidence
        {
            Kind = "contested-key",
            SubjectNodeId = nodeId,
            ConsensusDate = operation.TargetDate,
            DetectedByNodeId = _identity.NodeId,
            Reason = leader == null
                ? "Different verify keys claim this node for the same day; undecided (tie)."
                : $"Different verify keys claim this node for the same day; record {leader.Fingerprint} leads.",
            Versions = all.Select(ConsensusEvidenceStore.From).ToList(),
            PenalizedNodeIds = penalized,
        }, _logger);

        return leader == null ? null : leaderGroup.Key;
    }

    /// <summary>Puts our current opinion of a node into its staged record (after an event changed it).</summary>
    private void RefreshStagedOpinion(WeightedConsensusNode node, ConsensusMergeOperation operation)
    {
        SetOpinion(node);
        try
        {
            string path = Path.Combine(operation.IterDir, $"{node.NodeData.Identity.NodeId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(node, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>
    /// Verifies historical signature envelopes against frozen historical keys in ConsensusStore.
    /// </summary>
    private bool VerifyHistoricalSignatures(PeerNodeTransferred candidateNode, byte[] nodeHash, string targetNodeId)
    {
        if (candidateNode.Signatures == null || candidateNode.Signatures.Count == 0)
            return false;

        foreach (var envelope in candidateNode.Signatures)
        {
            if (envelope == null || string.IsNullOrEmpty(envelope.DayKey) || envelope.Signature == null || envelope.Signature.Length == 0)
                continue;

            var histPeer = _consensusStore.GetHistoricalPeer(envelope.DayKey, targetNodeId);
            if (histPeer?.Identity?.PublicVerifyKey == null || histPeer.Identity.PublicVerifyKey.Length == 0)
                continue;

            byte[] signedPayload;
            if (envelope.Nonce != null && envelope.Nonce.Length > 0)
            {
                signedPayload = new byte[envelope.Nonce.Length + nodeHash.Length];
                Buffer.BlockCopy(envelope.Nonce, 0, signedPayload, 0, envelope.Nonce.Length);
                Buffer.BlockCopy(nodeHash, 0, signedPayload, envelope.Nonce.Length, nodeHash.Length);
            }
            else
            {
                signedPayload = nodeHash;
            }

            if (P2PCrypto.TestSignature(signedPayload, histPeer.Identity.PublicVerifyKey, envelope.Signature))
            {
                return true; // Direct lineage verified
            }
        }

        return false;
    }
}