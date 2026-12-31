using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;


using P2PModule.Infrastructure;
using P2PModule.Models;

using SIPSorcery.Net;

namespace P2PModule.Models;

public class PeerImmutableData
{
    public string NodeId { get; set; } = string.Empty;
    public byte[] PublicEncryptionKey { get; set; } = new byte[0];
    public byte[] PublicVerifyKey { get; set; } = new byte[0];
    //public byte[] PublicRefreshKey { get; set; } = new byte[0];

    //signature that verifies that our data exchanged is correct
    public List<string> Roles { get; set; } = new(); //self-reported roles
    //self-advertised signaling endpoints for faster connection
    public List<string> SignalingEndpoints { get; set; } = new();
    /// <summary>
    /// Ids of consensus channels (see Common.Interfaces.Consensus.IConsensusChannel) this node currently
    /// supports and is willing to run epidemic consensus on. Deliberately separate from Roles, which
    /// governs network-level access/promotion decisions (tracker, ...) and must not
    /// be repurposed for this.
    /// </summary>
    public List<string> ConsensusChannels { get; set; } = new();
    public DateTime SignatureTime { get; set; } = DateTime.MinValue;//actually date matters here
    public byte[] Signature { get; set; } = new byte[0];

    public byte[] GetNodeDataHash()
    {
        return SHA256.HashData(
            Convert.FromBase64String(P2PCrypto.CrCompliantStr(
                $"{NodeId}|{Convert.ToBase64String(PublicEncryptionKey)}|{string.Join(",", Roles)}|{string.Join(",", SignalingEndpoints)}|{string.Join(",", ConsensusChannels)}|{Convert.ToBase64String(PublicVerifyKey)}|{SignatureTime}")));
    }
}


public class SignatureEnvelope
{
    public string DayKey { get; set; } = string.Empty;
    public byte[] Nonce { get; set; } = Zero.Byte;
    public byte[] Signature { get; set; } = Zero.Byte;
}

public class PeerNodeTransferred
{
    public PeerImmutableData Identity { get; set; } = new();
    public List<SignatureEnvelope> Signatures { get; set; } = new();
    public int SignatureScore { get; set; } = 0;
    //public Dictionary<string, byte[]> Refresh { get; set; } = new();
    /// <summary>The sender's rating of this node (-100..100), from its OWN evidence only. Opinion, not signed.</summary>
    public double TrustScore { get; set; } = 0;
    /// <summary>The sender's own evidence about this node (never what it heard from others). Opinion, not signed.</summary>
    public double OwnFor { get; set; }
    public double OwnAgainst { get; set; }
    public double OwnTrap { get; set; }

    public DateTime LastSeen { get; set; } = DateTime.MinValue;
}

public class PeerNodeHistoric : PeerNodeTransferred
{
    public PeerNodeHistoric()
    {
    }

    public PeerNodeHistoric(PeerNodeTransferred nodeFrom)
    {
        Identity = nodeFrom.Identity;
        LastSeen = nodeFrom.LastSeen;
        TrustScore = nodeFrom.TrustScore;
    }

    // Relay Gateway Tracking
    //so we are not lost when we are reloading
    //not really important for immediate save
    public HashSet<string> LastSeenByNodeId { get; set; } = new();
    //records are considered verified when they can correctly verify signatures in hash chain
    //or are correctly based upon previous 
    public bool IsVerified { get; set; } = false;
}

public class PeerNodeRuntime : PeerNodeHistoric
{
    public PeerNodeRuntime()
    {
    }

    public PeerNodeRuntime(PeerNodeTransferred nodeFrom) : base(nodeFrom)
    {
        Identity = nodeFrom.Identity;
        LastSeen = nodeFrom.LastSeen;
        TrustScore = nodeFrom.TrustScore;
    }

    public PeerNodeRuntime(PeerNodeHistoric nodeFrom) : base(nodeFrom)
    {
        LastSeenByNodeId = nodeFrom.LastSeenByNodeId;
        TrustScore = nodeFrom.TrustScore;
    }

    // Time Dilation Metric
    public long ClockOffsetMs { get; set; } = 0;

    //node transition signature updates
    //is obtained on handshake
    //if one hits in history - means node is what they say they are
    //public Dictionary<string, byte[]> NodeUpdateSignature { get; set; } = new();

    public void UpdateFrom(PeerNodeHistoric node)
    {
        LastSeen = node.LastSeen;
        //TrustScore = node.TrustScore;
    }
}

public class NodePersistentState
{
    public string NodeId { get; set; } = string.Empty;
    public HashSet<string> IndexEpochs { get; set; } = new();
    public string LastIndexEpoch { get; set; } = string.Empty;
    //persistent info
    /// <summary>Rating -100..100 as last computed (cache for sorting and pages; RatingService computes it fresh).</summary>
    public double TrustScore { get; set; } = 0;
    public DateTime LastUpdate { get; set; } = DateTime.MinValue;

    // Own evidence about this node (see RatingService), as of EvidenceUpdated (decay applies from then)
    /// <summary>r: own evidence for (passed handshakes / challenges).</summary>
    public double EvidenceFor { get; set; }
    /// <summary>s: own evidence against (failed challenges, protocol misbehaviour, slander).</summary>
    public double EvidenceAgainst { get; set; }
    /// <summary>s_trap: own cryptographic proofs against it, K each.</summary>
    public double EvidenceTrap { get; set; }
    /// <summary>Evidence against that is not our own observation (unproven accusations taken in, accuser stakes): never reported on.</summary>
    public double EvidenceIndirect { get; set; }
    public DateTime EvidenceUpdated { get; set; } = DateTime.MinValue;
    // Opinion agreement (social group): how often this node's reports were within the line of the other voters'
    // median (or backed by our own evidence) vs past it, decayed from AgreementUpdated. Not evidence about its behaviour.
    public double AgreementFor { get; set; }
    public double AgreementAgainst { get; set; }
    public DateTime AgreementUpdated { get; set; } = DateTime.MinValue;
    /// <summary>Why our evidence against it is there (kind, count, days, last text): shared, signed, in our trust bundle.</summary>
    public List<P2PModule.Services.Rating.TrustReason> Reasons { get; set; } = new();
    /// <summary>Hashes of proofs already counted against it (a proof arriving again in other bundles counts once).</summary>
    public List<string> ProofHashes { get; set; } = new();
    /// <summary>Other nodes' own evidence about this node, by reporter (one step only: reporters pass only their own).</summary>
    public Dictionary<string, TrustReport> Reports { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A reporter's own evidence about one node, as received.</summary>
public class TrustReport
{
    public double For { get; set; }
    public double Against { get; set; }
    /// <summary>The reporter's trapdoor evidence: only the increase is used, as unproven accusations.</summary>
    public double Trap { get; set; }
    public DateTime ReceivedUtc { get; set; }
}