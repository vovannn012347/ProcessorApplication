using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Infrastructure;
using P2PModule.Interfaces;
using P2PModule.Services.Connection;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

namespace P2PModule.Services.Maintenance;

/// <summary>
/// Relay integrity probes. A single relayed packet that fails to verify at its destination is just dropped - we cannot
/// prove which hop changed it, so no one is blamed (a corrupt relay must not be able to frame an honest origin). Instead
/// we probe relays at random: we hand a relay R a nonce blob we signed, addressed to a third node D that R can reach,
/// and ask R to deliver it and bring back D's signed receipt. D signs the hash of the bytes it actually received.
/// - receipt hash == what we sent  -> R is faithful (a good sample);
/// - receipt hash != what we sent  -> R delivered different bytes than we signed: our signed original plus D's signed
///   receipt are a cryptographic proof that the relay we entrusted tampered, so R gets the full-force (Trapdoor) penalty;
/// - no receipt while D is reachable, repeatedly -> R is systematically dropping/misrouting: a withholding penalty.
/// - R says it has no live link to D -> no sample at all (an honest relay cannot deliver to a node it is not linked to;
///   counting that as a drop penalized every honest node once the session closed its extra links);
/// - a receipt signed by a node other than D -> misrouted: a fail sample.
/// Runs everywhere (a real defence); off when RelayProbeMinutes = 0.
/// </summary>
public sealed class RelayIntegrityProbeService : BackgroundService
{
    public const string ForwardCommand = "RelayProbeForward";   // asked of the relay R
    public const string DeliverCommand = "RelayProbeDeliver";   // asked of the final node D

    private readonly IP2PRouterService _router;
    private readonly IPeerConnectionManager _connections;
    private readonly IPeerTracker _peerTracker;
    private readonly INodeIdentityService _identity;
    private readonly IRatingService _rating;
    private readonly IOptionsMonitor<RatingSettings> _settings;
    private readonly IOptionsMonitor<P2PSettings> _p2p;
    private readonly IEvilBehaviour? _evil;
    private readonly ILogger<RelayIntegrityProbeService> _logger;

    // per relay: a rolling window of recent probe outcomes (true = delivered intact)
    private readonly Dictionary<string, Queue<bool>> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public RelayIntegrityProbeService(IP2PRouterService router, IPeerConnectionManager connections, IPeerTracker peerTracker,
        INodeIdentityService identity, IRatingService rating, IOptionsMonitor<RatingSettings> settings,
        IOptionsMonitor<P2PSettings> p2p, ILogger<RelayIntegrityProbeService> logger, IEvilBehaviour? evil = null)
    {
        _router = router; _connections = connections; _peerTracker = peerTracker; _identity = identity;
        _rating = rating; _settings = settings; _p2p = p2p; _logger = logger; _evil = evil;
    }

    // Properties, not fields: System.Text.Json ignores public fields by default, so with fields every probe and
    // receipt went over the wire as "{}" - each probe "failed" and every honest relay was penalized for withholding.
    private sealed class Probe
    {
        public string Nonce { get; set; } = ""; public string Origin { get; set; } = ""; public string Final { get; set; } = "";
        public string Blob { get; set; } = ""; public string Sig { get; set; } = "";
        public string VerifyKey { get; set; } = "";   // the signer's day verify key (day keys rotate; records lag behind)
    }
    private sealed class Receipt
    {
        public string Nonce { get; set; } = ""; public string Origin { get; set; } = ""; public string Final { get; set; } = "";
        public string RecvHash { get; set; } = ""; public bool Ok { get; set; } public string Sig { get; set; } = ""; public bool NoLink { get; set; }
        public string VerifyKey { get; set; } = "";
    }

    private enum SigCheck { Valid, Bad, Unknown }

    /// <summary>
    /// A signature by nodeId made with the day key it carries. Day keys rotate every day and the record we hold for a node
    /// can still have yesterday's: like trust bundles, a carried key that differs from the known one is Unknown (no
    /// sample), not a lie. Bad only when the signature fails with the key it claims.
    /// </summary>
    private SigCheck CheckSig(string nodeId, string keyB64, string content, string sigB64)
    {
        byte[] key, sig;
        try { key = Convert.FromBase64String(keyB64 ?? ""); sig = Convert.FromBase64String(sigB64 ?? ""); }
        catch { return SigCheck.Bad; }
        if (key.Length == 0 || sig.Length == 0) return SigCheck.Unknown;
        bool ok;
        try { ok = P2PCrypto.TestSignature(content, key, sig); } catch { ok = false; }
        if (!ok) return SigCheck.Bad;
        var known = _peerTracker.GetPeer(nodeId)?.Identity?.PublicVerifyKey;
        return known != null && known.Length > 0 && known.AsSpan().SequenceEqual(key) ? SigCheck.Valid : SigCheck.Unknown;
    }

    private static string Hash(string s) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static string ProbeContent(string nonce, string origin, string final, string blobHash) => $"RELAYPROBE|{nonce}|{origin}|{final}|{blobHash}";
    private static string ReceiptContent(Receipt r) => $"RELAYRECEIPT|{r.Nonce}|{r.Origin}|{r.Final}|{r.RecvHash}|{(r.Ok ? 1 : 0)}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _router.RegisterCommandHandler(ForwardCommand, HandleForwardAsync);
        _router.RegisterCommandHandler(DeliverCommand, HandleDeliverAsync);
        try { await Task.Delay(TimeSpan.FromSeconds(75), stoppingToken); } catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            double minutes = _settings.CurrentValue.RelayProbeMinutes;
            if (minutes > 0)
            {
                try { await RunRoundAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { _logger.LogDebug(ex, "[Relay Probe] round failed"); }
            }
            try { await Task.Delay(TimeSpan.FromMinutes(minutes > 0 ? Math.Max(0.1, minutes) : 5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ---------------- prober (origin A) ----------------
    private async Task RunRoundAsync(CancellationToken ct)
    {
        string me = _identity.NodeId;
        var neighbours = _connections.GetActiveConnections()
            .Where(c => c != null && c.IsHandshaked && !string.IsNullOrEmpty(c.NodeId))
            .Select(c => c.NodeId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var directSet = neighbours.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int perRound = Math.Max(1, _settings.CurrentValue.RelayProbePerRound);

        foreach (var relay in neighbours.OrderBy(_ => Guid.NewGuid()).Take(perRound))
        {
            if (ct.IsCancellationRequested) break;
            // a node D that this relay has seen, that we do NOT reach directly (so the relay is really exercised)
            var final = _peerTracker.GetAvailableNodes(PeerTracker.DefaultNodeComparer)
                .Select(n => n.Identity?.NodeId)
                .Where(id => !string.IsNullOrEmpty(id) && !id!.Equals(me, StringComparison.OrdinalIgnoreCase)
                             && !id.Equals(relay, StringComparison.OrdinalIgnoreCase) && !directSet.Contains(id)
                             && _peerTracker.GetPeer(id)?.LastSeenByNodeId?.Contains(relay) == true)
                .OrderBy(_ => Guid.NewGuid()).FirstOrDefault();
            if (final == null) continue;
            await ProbeAsync(relay, final!, ct);
        }
    }

    private async Task ProbeAsync(string relay, string final, CancellationToken ct)
    {
        string me = _identity.NodeId, nonce = Guid.NewGuid().ToString("N");
        string blob = nonce + ":" + Guid.NewGuid().ToString("N");
        string sentHash = Hash(blob);
        var keys = _identity.GetDayKeys();
        string sig = Convert.ToBase64String(P2PCrypto.SignData(ProbeContent(nonce, me, final, sentHash), keys.PrivateSignatureKey));
        var probe = new Probe { Nonce = nonce, Origin = me, Final = final, Blob = blob, Sig = sig, VerifyKey = Convert.ToBase64String(keys.PublicVerifyKey) };

        var result = await _router.SendRequestAsync(relay, ForwardCommand, JsonSerializer.Serialize(probe),
            // longer than the relay's own wait for D (channel restart wait + its 10 s request), so a slow but honest relay is not a "drop"
            new RouteSettings { Timeout = TimeSpan.FromSeconds(30), CancellationToken = ct });

        if (!result.IsSuccess || string.IsNullOrEmpty(result.Payload)) { Fail(relay, final, "no answer from the relay"); return; }
        Receipt? r = null;
        try { r = JsonSerializer.Deserialize<Receipt>(result.Payload); } catch { }
        if (r == null) { Fail(relay, final, "unreadable answer"); return; }
        if (r.NoLink)
        {
            _logger.LogDebug("[Relay Probe] {Relay} has no live link to {Final}: no sample.", relay, final);
            return;   // not the relay's fault - it cannot deliver to a node it is not linked to
        }
        if (string.IsNullOrEmpty(r.Sig)) { Fail(relay, final, "the relay brought no receipt"); return; }

        // a receipt from some other node: the relay delivered our probe elsewhere (misroute) - if that node really signed it
        if (!string.IsNullOrEmpty(r.Final) && !r.Final.Equals(final, StringComparison.OrdinalIgnoreCase))
        {
            var other = CheckSig(r.Final, r.VerifyKey, ReceiptContent(r), r.Sig);
            if (other == SigCheck.Valid) Fail(relay, final, $"misrouted to {r.Final}");
            else if (other == SigCheck.Bad) Fail(relay, final, "forged receipt");
            return;   // Unknown: cannot tell who signed it - no sample
        }

        // the receipt must be signed by D (the final node)
        var dCheck = CheckSig(final, r.VerifyKey, ReceiptContent(r), r.Sig);
        if (dCheck == SigCheck.Unknown) return;   // D's key is newer than the record we hold (or none): no sample
        if (dCheck == SigCheck.Bad) { Fail(relay, final, "forged receipt (signature fails with the key it carries)"); return; }

        // D's own hash of what it received decides - D's "Ok" only says whether D could check OUR signature, which
        // fails whenever D holds our previous day key (that once read as tampering: a trapdoor penalty on an honest relay)
        if (string.Equals(r.RecvHash, sentHash, StringComparison.Ordinal)) { Record(relay, true); return; }

        // D's signed receipt says it received different bytes than we signed: the relay we entrusted tampered. Proof.
        _logger.LogWarning("[Relay Probe] {Relay} delivered a corrupted packet to {Final}: we signed {Sent}, {Final} received {Got}. Cryptographic proof; full penalty.",
            relay, final, sentHash, r.RecvHash);
        _rating.Record(relay, TrustEvent.Trapdoor, $"relay corrupted a probed packet to {final} (our signed original vs {final}'s signed receipt)");
        try
        {
            ConsensusEventLog.Write(_p2p.CurrentValue.DataStoragePath, me, "relay-tamper", null, new Dictionary<string, object?>
            {
                ["relay"] = relay, ["final"] = final, ["nonce"] = nonce, ["sentHash"] = sentHash, ["recvHash"] = r.RecvHash,
                ["originSig"] = sig, ["receiptSig"] = r.Sig,
            });
        }
        catch { }
        Record(relay, false);
    }

    private void Fail(string relay, string final, string why)
    {
        _logger.LogInformation("[Relay Probe] probe via {Relay} to {Final} failed: {Why}.", relay, final, why);
        Record(relay, false);
    }

    private void Record(string relay, bool intact)
    {
        int window = Math.Max(2, _settings.CurrentValue.RelayProbeWindow);
        int threshold = Math.Max(1, _settings.CurrentValue.RelayProbeFailThreshold);
        bool systematic = false; int fails = 0;
        lock (_lock)
        {
            if (!_history.TryGetValue(relay, out var q)) _history[relay] = q = new Queue<bool>();
            q.Enqueue(intact);
            while (q.Count > window) q.Dequeue();
            fails = q.Count(x => !x);
            if (q.Count >= window && fails >= threshold) { systematic = true; q.Clear(); }
        }
        if (systematic)
        {
            _logger.LogWarning("[Relay Probe] {Relay} failed {Fails} of the last {Window} integrity probes (drops / misroutes): penalizing as withholding.", relay, fails, window);
            _rating.Record(relay, TrustEvent.Withheld, $"failed {fails} of {window} relay integrity probes");
        }
    }

    // ---------------- relay (R): forward the probe to D, bring back the receipt ----------------
    private async Task<string> HandleForwardAsync(string fromNodeId, Models.Network.P2PPacketEnvelope frame, CancellationToken ct)
    {
        Probe? p = null;
        try { p = JsonSerializer.Deserialize<Probe>(frame.SerializedPayload ?? ""); } catch { }
        if (p == null || string.IsNullOrEmpty(p.Final)) return JsonSerializer.Serialize(new Receipt());

        // swarm test only: a malicious relay misbehaves here exactly as it would on the raw relay path
        var tamper = _evil?.OnRelayForward(fromNodeId, new Models.Network.P2PPacketEnvelope
        { CommandType = "RelayProbe", TargetNodeId = p.Final, SenderNodeId = p.Origin, SerializedPayload = p.Blob }) ?? RelayTamper.Pass;
        if (tamper.Action == RelayAction.Drop) throw new Exception("relay dropped the probe");
        if (tamper.Action == RelayAction.Delay) { try { await Task.Delay(tamper.DelayMs, ct); } catch { } }
        if (tamper.Action == RelayAction.Corrupt && p.Blob.Length > 0)
        {
            var c = p.Blob.ToCharArray(); c[c.Length / 2] = (char)(c[c.Length / 2] ^ 0x20); p.Blob = new string(c);
        }
        string final = p.Final;
        if (tamper.Action == RelayAction.Misroute)
        {
            var alt = _connections.GetActiveConnections().Where(x => x?.NodeId != null && !x.NodeId.Equals(final, StringComparison.OrdinalIgnoreCase)
                        && !x.NodeId.Equals(fromNodeId, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.NodeId!).OrderBy(_ => Guid.NewGuid()).FirstOrDefault();
            if (alt != null) final = alt;
        }

        // an honest relay can only deliver over a live link; say so instead of failing (the origin takes no sample)
        bool linked = _connections.GetActiveConnections().Any(x => x != null && x.IsHandshaked
                        && string.Equals(x.NodeId, final, StringComparison.OrdinalIgnoreCase));
        if (!linked) return JsonSerializer.Serialize(new Receipt { Nonce = p.Nonce, Origin = p.Origin, Final = p.Final, NoLink = true });

        var inner = new Probe { Nonce = p.Nonce, Origin = p.Origin, Final = p.Final, Blob = p.Blob, Sig = p.Sig };
        var r = await _router.SendRequestAsync(final, DeliverCommand, JsonSerializer.Serialize(inner),
            new RouteSettings { Timeout = TimeSpan.FromSeconds(10), CancellationToken = ct });
        return r.IsSuccess && !string.IsNullOrEmpty(r.Payload) ? r.Payload! : JsonSerializer.Serialize(new Receipt());
    }

    // ---------------- final node (D): verify the origin's signature over what we received, sign a receipt ----------------
    private Task<string> HandleDeliverAsync(string fromNodeId, Models.Network.P2PPacketEnvelope frame, CancellationToken ct)
    {
        Probe? p = null;
        try { p = JsonSerializer.Deserialize<Probe>(frame.SerializedPayload ?? ""); } catch { }
        var receipt = new Receipt();
        if (p == null || string.IsNullOrEmpty(p.Origin)) return Task.FromResult(JsonSerializer.Serialize(receipt));

        string recvHash = Hash(p.Blob);
        receipt.Nonce = p.Nonce; receipt.Origin = p.Origin; receipt.Final = _identity.NodeId; receipt.RecvHash = recvHash;

        // informational: whether the bytes we got match the origin's signature (the origin decides by our hash)
        receipt.Ok = CheckSig(p.Origin, p.VerifyKey, ProbeContent(p.Nonce, p.Origin, p.Final, recvHash), p.Sig) != SigCheck.Bad;

        var keys = _identity.GetDayKeys();
        receipt.VerifyKey = Convert.ToBase64String(keys.PublicVerifyKey);
        receipt.Sig = Convert.ToBase64String(P2PCrypto.SignData(ReceiptContent(receipt), keys.PrivateSignatureKey));
        return Task.FromResult(JsonSerializer.Serialize(receipt));
    }
}
