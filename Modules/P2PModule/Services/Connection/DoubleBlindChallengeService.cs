
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using P2PModule.Configuration;
using P2PModule.Infrastructure;
using P2PModule.Interfaces;
using P2PModule.Models;
using P2PModule.Models.Network;
using P2PModule.Services.Persistence;
using P2PModule.Services.Rating;

using SIPSorcery.Net;


/// <summary>
/// State tracking class containing the mutual handshake transaction parameters.
/// </summary>
/// 
public class HandshakeSession
{
    public enum HandshakeType
    {
        Outgoing,
        Inbound
    } 

    public Guid HandshakeId { get; set; }
    public string PeerNodeId { get; set; } = string.Empty;
    public HandshakeType HandshakeDirection { get; set; }
    public HandshakeChallengeRequest Request { get; set; } = null!;
    //expectation for outgoing request, results for incoming
    public Dictionary<string, byte[]> ResponseExpectation { get; set; } = new();
    public HandshakeChallengeResponse Response { get; set; } = null!;
    //expectation for outgoing request, results for incoming
    public Dictionary<string, byte[]> ConfirmationExpectation { get; set; } = new();
    public HandshakeConfirmation Confirmation { get; set; } = null!;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public bool Mismatch { get; set; }
    public bool Handshaked { get; set; }

    /// <summary>Witness check: offered hash -> (node, day, that node's encryption key of that day) as we hold it.</summary>
    public Dictionary<string, (string Node, string Day, byte[] Key)> WitnessPairs { get; set; } = new();
    /// <summary>Responder side: the offers it picked (both hold them), in the order checked.</summary>
    public List<string> WitnessPicks { get; set; } = new();
    public int PassedChallenges { get; set; }
    public int FailedChallenges { get; set; }
    public int UnknownChallenges { get; set; }
    public double Confidence { get; set; }

    /// <summary>
    /// UTC day this handshake was started on. Today's keys are always challenged (the peer's identity carries them),
    /// so a peer without shared history can still prove it holds the keys of the identity it presents.
    /// Today's checks are a gate only; they don't count towards Confidence/reputation.
    /// </summary>
    public string TodayKey { get; set; } = global::P2PModule.P2PTime.UtcNow.ToString("yyyy-MM-dd");
}


public class DoubleBlindChallengeService : IChallengeService, IDisposable
{
    private readonly ILogger<DoubleBlindChallengeService> _logger;
    private readonly IOptionsMonitor<P2PSettings> _settings;
    private readonly IOptionsMonitor<RatingSettings> _settingsRating;
    private readonly IOptionsMonitor<StorageSettings> _storageSettings;
    private readonly IPeerTracker _peerTracker;
    private readonly INodeIdentityService _identity;
    private readonly IRatingService _ratingService;
    private readonly IConsensusStore _archiveStore;
    //private readonly IServiceScopeFactory _scopeFactory;

    private readonly Timer _cleanupTimer;
    private readonly TimeSpan _challengeLifetime = TimeSpan.FromSeconds(30);//unhandshaked expiry
    private HashSet<string> _todayRequestedDays = new();

    //two ways of accessing sessions
    private readonly ConcurrentDictionary<Guid, HandshakeSession> _handshakeSessions = new ConcurrentDictionary<Guid, HandshakeSession>();
    private readonly ConcurrentDictionary<string, HandshakeSession> _nodeHandshakes = new ConcurrentDictionary<string, HandshakeSession>();

    public event Action<HandshakeSession>? OnHandshakeAuditFailed;
    private void InvokeOnHandshakeAuditFailed(HandshakeSession session)
    {
        var handlers = OnHandshakeAuditFailed?.GetInvocationList();

        if (handlers != null)
        {
            foreach (Action<HandshakeSession> handler in handlers)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        handler(session);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Handshake audit handler failed.");
                    }
                });
            }
        }
    }
    public string HandshakeStartCommand => "HandshakeRequest";
    public bool IsHandshakeCommand(string commandType) => HandshakeCommands.Contains(commandType);
    private string[] HandshakeCommands => new string[] { "HandshakeRequest", "HandshakeResponse", "HandshakeConfirmation" };

    public DoubleBlindChallengeService(
        ILogger<DoubleBlindChallengeService> logger,
        IOptionsMonitor<P2PSettings> settings,
        IOptionsMonitor<RatingSettings> settingsRating,
        IOptionsMonitor<StorageSettings> storageSettings,
        IPeerTracker peerTracker,
        INodeIdentityService identity,
        IRatingService ratingService,
        IConsensusStore archiveStore//,
        //IServiceScopeFactory scopeFactory
        )
    {
        _peerTracker = peerTracker;
        _archiveStore = archiveStore;
        //_cryptoEngine = cryptoEngine;
        _ratingService = ratingService;
        _identity = identity;
        _settings = settings;
        _settingsRating = settingsRating;
        _storageSettings = storageSettings;
        _logger = logger;

        var handshakeTimeout = _settings.CurrentValue.DefaultHandshakeTimeoutSeconds;

        _cleanupTimer = new Timer(CleanStaleTokens, null,
            TimeSpan.FromSeconds(handshakeTimeout * 2),
            TimeSpan.FromSeconds(handshakeTimeout * 2));

        _challengeLifetime = TimeSpan.FromSeconds((int)(handshakeTimeout * 1.5));
        //_scopeFactory = scopeFactory;
    }

    public void RegisterHandshakedNode(string nodeId) => RegisterHandshakedNode(nodeId, null);

    /// <summary>
    /// Records the peer of a completed handshake. The session is looked up by its handshake id: by node id alone
    /// it could be a different, still-running handshake with the same peer (both sides connecting at once, e.g. a
    /// tracker dialling back a node that just connected to it), whose Response/Confirmation isn't there yet.
    /// </summary>
    private void RegisterHandshakedNode(string nodeId, Guid? handshakeId)
    {
        HandshakeSession? session = null;
        if (handshakeId.HasValue) _handshakeSessions.TryGetValue(handshakeId.Value, out session);
        if (session == null) _nodeHandshakes.TryGetValue(nodeId, out session);
        if (session == null) return;

        PeerImmutableData? identity;
        List<SignatureEnvelope> signatures;
        if (session.HandshakeDirection == HandshakeSession.HandshakeType.Inbound)
        {
            identity = session.Request?.Identity;
            signatures = session.Confirmation?.RequestedSignatures?.Values.ToList() ?? new List<SignatureEnvelope>();
        }
        else
        {
            identity = session.Response?.Identity;
            signatures = session.Response?.RequestedSignatures?.Values.ToList() ?? new List<SignatureEnvelope>();
        }

        if (identity == null)
        {
            _logger.LogWarning("[Challenge Engine] Handshake {Id} with {NodeId} has no peer identity yet; not registered.", session.HandshakeId, nodeId);
            return;
        }

        // The completed handshake is the node's current one (IsRecentlyHandshaked / HTTP signalling read it).
        _nodeHandshakes[nodeId] = session;

        var peerNode = _peerTracker.GetPeer(identity.NodeId);
        if (peerNode != null)
        {
            peerNode.Identity = identity;
            peerNode.LastSeen = global::P2PModule.P2PTime.UtcNow;
            peerNode.Signatures = signatures;
            //peerNode.Refresh.Clear();
        }
        else
        {
            peerNode = new PeerNodeRuntime
            {
                Identity = identity,
                LastSeen = global::P2PModule.P2PTime.UtcNow,
                Signatures = signatures,
            };
        }

        _peerTracker.UpdatePeerAsync(peerNode);
    }

    /// <summary>A new handshake with a peer doesn't hide a completed one until it completes itself.</summary>
    private void TrackNodeHandshake(string nodeId, HandshakeSession session)
    {
        if (_nodeHandshakes.TryGetValue(nodeId, out var current) && current.Handshaked && !ReferenceEquals(current, session))
            return;
        _nodeHandshakes[nodeId] = session;
    }

    #region Handshake stages

    private (List<ChallengeEnvelope>, Dictionary<string, byte[]>) GenerateChallengeEnvelopes(
        string proverNodeId, //node we need to make explicit challenge for
        Random rng,
        string todayKey,
        byte[]? proverCurrentEncryptionKey = null) // from the identity the prover just sent us: today's envelope
    {
        var envelopes = new List<ChallengeEnvelope>();
        Dictionary<string, byte[]> expectedResults = new();

        // Today: always possible, the prover's identity carries its current key
        if (proverCurrentEncryptionKey != null && proverCurrentEncryptionKey.Length > 0)
        {
            byte[] todayNonce = new byte[32];
            RandomNumberGenerator.Fill(todayNonce);
            // Expected either way: if the key is unusable no envelope goes out, so the prover can't answer and fails today's check
            expectedResults[todayKey] = todayNonce;
            try
            {
                envelopes.Add(new ChallengeEnvelope
                {
                    DayKey = todayKey,
                    EncryptedData = P2PCrypto.Encrypt(todayNonce, proverCurrentEncryptionKey)
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Challenge Engine] {NodeId} presented an unusable encryption key: {Msg}", proverNodeId, ex.Message);
            }
        }

        //get days that that node was ON
        var inDays = _peerTracker.GetRecordedEpochsForNode(proverNodeId)
            .OrderBy(_ => rng.Next()).Take(16).ToList();
        inDays.Remove(todayKey);

        int sinceresNeeded = rng.Next(2, 6);
        int fakesNeeded = rng.Next(2, 6);

        for (int i = 0; i < sinceresNeeded && i < inDays.Count; i++)
        {
            string chosenDay = inDays[i];
            var peer = _archiveStore.GetHistoricalPeer(chosenDay, proverNodeId);

            // Only a record whose identity was signed that day carries the prover's key of that day: a record "of
            // that day" can hold an older (pre-rotation) or newer identity, and the prover would then rightly fail
            if (peer?.Identity?.PublicEncryptionKey?.Length > 0 && peer.Identity.SignatureTime.ToString("yyyy-MM-dd") == chosenDay)
            {
                byte[] filledNonce = new byte[32];
                RandomNumberGenerator.Fill(filledNonce);

                var env = new ChallengeEnvelope()
                {
                    DayKey = chosenDay,
                    EncryptedData = P2PCrypto.Encrypt(filledNonce, peer.Identity.PublicEncryptionKey)
                };

                // Sincere record: result is expected to match the stuff
                expectedResults[chosenDay] = filledNonce;
                envelopes.Add(env);
            }
        }

        for (int i = sinceresNeeded; i < (sinceresNeeded + fakesNeeded) && i < inDays.Count; i++)
        {
            string chosenDay = inDays[i];
            var peer = _archiveStore.GetHistoricalPeer(chosenDay, proverNodeId);

            // Only a record whose identity was signed that day carries the prover's key of that day: a record "of
            // that day" can hold an older (pre-rotation) or newer identity, and the prover would then rightly fail
            if (peer?.Identity?.PublicEncryptionKey?.Length > 0 && peer.Identity.SignatureTime.ToString("yyyy-MM-dd") == chosenDay)
            {
                byte[] filledNonce = new byte[32];
                RandomNumberGenerator.Fill(filledNonce);

                var env = new ChallengeEnvelope()
                {
                    DayKey = chosenDay,
                    EncryptedData = P2PCrypto.Encrypt(filledNonce, peer.Identity.PublicEncryptionKey)
                };

                //we do not expect anything
                //expectedResults[chosenDay] = filledNonce;
                envelopes.Add(env);
            }
        }

        return (envelopes, expectedResults);
    }

    /// <summary>
    /// Processes and decrypts incoming envelopes sequentially using historical consensus keys.
    /// Flags protocol contradictions out-of-bounds to prevent timing and error profiling attacks.
    /// </summary>
    public Dictionary<string, byte[]> ProcessEnvelopes(List<ChallengeEnvelope> envelopes)
    {
        var decryptedMap = new Dictionary<string, byte[]>();

        string todayKey = global::P2PModule.P2PTime.UtcNow.ToString("yyyy-MM-dd");
        foreach (var env in envelopes)
        {
            // Today = the current key, the one our identity advertises (a history entry for today could hold an older one)
            var privateKey = env.DayKey == todayKey ? _identity.PrivateKey : _identity.GetPrivateKey(env.DayKey);

            if (privateKey != null)
            {
                decryptedMap[env.DayKey] = P2PCrypto.Decrypt(env.EncryptedData, privateKey);
            }
            else
            {
                //decrypt anyway
                decryptedMap[env.DayKey] = P2PCrypto.Decrypt(env.EncryptedData, _identity.PrivateKey);
            }
        }

        return decryptedMap;
    }

    /// <summary>
    /// Generates and signs a SignatureEnvelope for a given day key by fetching its matching private certificate.
    /// </summary>
    /// <param name="day">The target epoch day identifier (e.g., "YYYY-MM-DD").</param>
    /// <returns>A signed SignatureEnvelope ready for transmission, or null if key material is missing.</returns>
    public SignatureEnvelope? GenerateSignature(string day, byte[] incomingHash)
    {
        if (string.IsNullOrEmpty(day)) return null;
        _identity.EnsureKeysForToday();

        byte[] nonce = new byte[32],
            nonceSigned = new byte[32 + incomingHash.Length];
        RandomNumberGenerator.Fill(nonce);

        Buffer.BlockCopy(nonce, 0, nonceSigned, 0, nonce.Length);
        Buffer.BlockCopy(incomingHash, 0, nonceSigned, 32, incomingHash.Length);

        // Fetch private signature certificate for the historical day.
        // Today = the current key, the one our identity advertises (a history entry for today could hold an older one).
        byte[]? privateKey = day == global::P2PModule.P2PTime.UtcNow.ToString("yyyy-MM-dd")
            ? _identity.PrivateSignatureKey
            : _identity.GetPrivateCertificate(day);

        // A past day we hold no key for (we did not exist yet, or our history was reset): say nothing. Signing it
        // with today's key could only fail against the verifier's record of that day and count as a FAILED check;
        // an omitted day counts as unknown.
        bool requestedToday = day == global::P2PModule.P2PTime.UtcNow.ToString("yyyy-MM-dd");
        if ((privateKey == null || privateKey.Length == 0) && !requestedToday)
        {
            _logger.LogInformation("[Blind Challenge] No key of ours for {Day}: that day is left unanswered.", day);
            return null;
        }
        if (privateKey == null || privateKey.Length == 0)
        {
            privateKey = _identity.PrivateSignatureKey;
        }

        if (privateKey == null || privateKey.Length == 0)
        {
            _logger.LogWarning("[Blind Challenge] Unable to generate SignatureEnvelope for day {Day}: Private key/certificate is missing.", day);
            return null;
        }

        try
        {
            byte[] signature = P2PCrypto.SignData(nonceSigned, privateKey);
            return new SignatureEnvelope
            {
                DayKey = day,
                Nonce = nonce,
                Signature = signature
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Blind Challenge] Asymmetric cryptographic signing failed for day {Day}", day);
            return null;
        }
    }

    /// <summary>
    /// Compiles signed signature envelopes for all requested days.
    /// </summary>
    public Dictionary<string, SignatureEnvelope> GenerateSignatures(byte[] hash)
    {
        return GenerateSignatureEnvelopes(_todayRequestedDays, hash);
    }


    /// <summary>
    /// Compiles signed signature envelopes for all requested days.
    /// </summary>
    private Dictionary<string, SignatureEnvelope> GenerateSignatureEnvelopes(IEnumerable<string> days, byte[] hash)
    {
        var result = new Dictionary<string, SignatureEnvelope>();
        if (days == null) return result;

        foreach (var day in days)
        {
            var envelope = GenerateSignature(day, hash);
            if (envelope != null)
            {
                result[day] = envelope;
            }
        }

        return result;
    }


    public HandshakeChallengeRequest CreateHandshakeRequest(string proverNodeId)
    {
        CleanExpiredChallenges();

        string todayKey = global::P2PModule.P2PTime.UtcNow.ToString("yyyy-MM-dd");

        _logger.LogInformation("[Challenge Engine] Compiling randomized challenge envelopes for peer: {PeerId}", proverNodeId);

        var request = new HandshakeChallengeRequest
        {
            Identity = _identity.GetImmutableData(),
            SenderUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        // Flat tracking dictionary map: Key = EncryptedData (practically collision-free), Value = (wasIn, DecryptedText)
        var challengeSession = new HandshakeSession
        {
            HandshakeId = Guid.NewGuid(),
            PeerNodeId = proverNodeId,
            HandshakeDirection = HandshakeSession.HandshakeType.Outgoing,
            Request = request,
            TodayKey = todayKey
        };
        var rng = new Random();

        int requests = rng.Next(4, 8);
        request.RequestedDays = _peerTracker.GetRecordedEpochsForNode(proverNodeId)
            .OrderBy(_ => rng.Next()).Take(requests).ToList();
        request.RequestedDays.Remove(todayKey);
        request.RequestedDays.Add(todayKey); // today's signature: checked against the identity in the response

        // No today envelope here: we don't have the prover's current identity yet (only a possibly stale one)
        var (challengeEnvelopes, expectations) = GenerateChallengeEnvelopes(proverNodeId, rng, todayKey);
        // Shuffle envelopes to obscure order
        request.Envelopes = challengeEnvelopes.OrderBy(_ => rng.Next()).ToList();
        challengeSession.ResponseExpectation = expectations;

        // Witness offers: third nodes (and days) we can vouch for
        request.WitnessSalt = RandomNumberGenerator.GetBytes(32);
        challengeSession.WitnessPairs = WitnessCandidates(request.WitnessSalt, proverNodeId, rng, maxCount: 40);
        request.WitnessOffers = challengeSession.WitnessPairs.Keys.ToList();

        _handshakeSessions[request.HandShakeId] = challengeSession;
        TrackNodeHandshake(proverNodeId, challengeSession);

        return request;
    }


    /// <summary>
    /// STEP 2: Process the incoming HandshakeChallengeRequest.
    /// Creates an inbound session tracking state, decrypts all envelopes blindly, 
    /// and implements the silent-disconnect penalty logic if validation contradictions are triggered.
    /// </summary>
    public HandshakeChallengeResponse ProcessChallengeRequestAsync(HandshakeChallengeRequest request)
    {
        _logger.LogInformation("[Challenge Engine] Step 2: Processing challenge handshake from: {NodeId}", request.Identity.NodeId);

        var localNodeId = _identity.GetLocalNodeId();
        var signalling = _identity.GetEndpoints();
        var response = new HandshakeChallengeResponse
        {
            HandShakeId = request.HandShakeId,
            Identity = _identity.GetImmutableData(),
            SenderUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        //
        //{
        //    NodeId = _identity.NodeId,
        //    PublicVerifyKey = _identity.PublicVerifyKey,
        //    PublicEncryptionKey = _identity.PublicKey,
        //    SignalingEndpoints = _identity.GetEndpoints(),
        //    Roles = _identity.GetCapacities(),
        //    SignatureTime = DateTime.UtcNow
        //},
        //response.Identity.Signature = P2PCrypto.SignData(response.Identity.GetNodeDataHash(), _identity.PrivateSignatureKey);

        // Initialize inbound session tracking
        string todayKey = global::P2PModule.P2PTime.UtcNow.ToString("yyyy-MM-dd");
        var inboundSession = new HandshakeSession
        {
            HandshakeId = request.HandShakeId,
            PeerNodeId = request.Identity.NodeId,
            HandshakeDirection = HandshakeSession.HandshakeType.Inbound,
            TodayKey = todayKey
        };
        inboundSession.Response = response;
        inboundSession.Request = request;

        // Blindly process all incoming envelopes
        // i prove that i know you
        response.EvaluationResults = ProcessEnvelopes(request.Envelopes);
        // response results expected
        inboundSession.ResponseExpectation = response.EvaluationResults; 

        //we prove who we are, we sign our stuff
        response.RequestedSignatures = GenerateSignatureEnvelopes(request.RequestedDays, response.Identity.GetNodeDataHash());

        var rng = new Random();

        int requests = rng.Next(4, 8);
        response.RequestedDays = _peerTracker.GetRecordedEpochsForNode(request.Identity.NodeId).OrderBy(_ => rng.Next()).Take(requests).ToList();
        response.RequestedDays.Remove(todayKey);
        response.RequestedDays.Add(todayKey); // today's signature: checked against the identity in the request

        // The initiator's identity is fresh, so also challenge its current encryption key
        var (challengeEnvelopes, expectations) = GenerateChallengeEnvelopes(
            request.Identity.NodeId, rng, todayKey, request.Identity.PublicEncryptionKey);
        // Shuffle envelopes to obscure order
        response.Envelopes = challengeEnvelopes.OrderBy(_ => rng.Next()).ToList();
        inboundSession.ConfirmationExpectation = expectations;

        // Witness check: of the initiator's offers, the pairs we hold too; pick 2-5, prove ours, expect its proofs
        if (request.WitnessSalt?.Length == 32 && request.WitnessOffers?.Count > 0)
        {
            var ours = WitnessCandidates(request.WitnessSalt, request.Identity.NodeId, rng, maxCount: int.MaxValue);
            var offered = new HashSet<string>(request.WitnessOffers);
            var mutual = ours.Where(p => offered.Contains(p.Key)).OrderBy(_ => rng.Next()).Take(rng.Next(2, 6)).ToList();
            if (mutual.Count > 0)
            {
                response.WitnessSalt = RandomNumberGenerator.GetBytes(32);
                foreach (var (hash, pair) in mutual)
                {
                    inboundSession.WitnessPairs[hash] = pair;
                    inboundSession.WitnessPicks.Add(hash);
                    response.WitnessProofs[hash] = WitnessProof("R", request.WitnessSalt, response.WitnessSalt, pair.Key);
                }
            }
        }

        // Cache the session state
        _handshakeSessions[request.HandShakeId] = inboundSession;
        TrackNodeHandshake(request.Identity.NodeId, inboundSession);

        return response;
    }

    /// <summary>
    /// STEP 3: Process challenge response.
    /// Evaluates responder's decrypted results, verifies timeline parameters, 
    /// Evaluates responders signatures
    /// decrypts responder's challenges, and generates a HandshakeConfirmation.
    /// </summary>
    public async Task<(HandshakeConfirmation?, bool)> ProcessChallengeResponse(HandshakeChallengeResponse response)
    {
        _logger.LogInformation("[Challenge Engine] Step 3: Processing challenge response from: {NodeId}", response.Identity.NodeId);

        var localNodeId = _identity.GetLocalNodeId();

        // Retrieve our original outgoing session
        if (!_handshakeSessions.TryGetValue(response.HandShakeId, out var session))
        {
            _logger.LogWarning("[Challenge Engine] Step 3: Handshake session {Id} not found or expired.", response.HandShakeId);
            return (null, false);
        }

        var confirmation = new HandshakeConfirmation
        {
            NodeId = localNodeId,
            HandShakeId = response.HandShakeId,
            VerifierReceivedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        session.Response = response;
        session.Confirmation = confirmation;

        // 0 today's gate: the identity is the one we asked for and correctly self-signed
        bool todayOk = IsIdentityGenuine(response.Identity, session.PeerNodeId);

        // 1 check decoding
        foreach (var expectation in session.ResponseExpectation)
        {
            bool isToday = expectation.Key == session.TodayKey;
            bool? matched = response.EvaluationResults.TryGetValue(expectation.Key, out var actualDecrypted)
                ? actualDecrypted.SequenceEqual(expectation.Value)
                : null;
            if (matched == null)
                _logger.LogWarning("[Challenge Engine] Responder omitted expected envelope result. Day: {Key}", expectation.Key);
            else if (matched == false)
                _logger.LogWarning("[Challenge Engine] Responder {NodeId} decrypted the envelope for {Day} wrongly.", session.PeerNodeId, expectation.Key);
            CountCheck(session, isToday, matched, ref todayOk);
        }

        // 2 verify signatures
        byte[] nodeIdentityHash = session.Response.Identity.GetNodeDataHash();
        foreach (var signatureDay in session.Request.RequestedDays)
        {
            bool isToday = signatureDay == session.TodayKey;
            bool? valid = VerifyDaySignature(signatureDay, isToday, response.Identity, session.PeerNodeId,
                response.RequestedSignatures, nodeIdentityHash);
            if (valid == null && !isToday && _archiveStore.GetHistoricalPeer(signatureDay, session.PeerNodeId) == null)
            {
                //we got some trash in our database, omit this
                _logger.LogWarning("[Handshake Security] Responder {nodeId} is not found on {day}.", session.PeerNodeId, signatureDay);
                continue;
            }
            if (valid == null && response.RequestedSignatures?.ContainsKey(signatureDay) != true)
                _logger.LogWarning("[Handshake Security] Responder {nodeId} omited signature day {day}.", session.PeerNodeId, signatureDay);
            CountCheck(session, isToday, valid, ref todayOk);
        }

        // 3 witness check: the responder's proofs for third nodes we both hold
        int witnessOk = 0, witnessAll = 0;
        if (session.Request.WitnessSalt != null && response.WitnessSalt?.Length == 32)
        {
            foreach (var (hash, proof) in response.WitnessProofs)
            {
                if (!session.WitnessPairs.TryGetValue(hash, out var pair)) continue;   // not one we offered: ignored
                bool same = CryptographicOperations.FixedTimeEquals(proof,
                    WitnessProof("R", session.Request.WitnessSalt, response.WitnessSalt, pair.Key));
                ReportWitness(session, pair, same);
                CountCheck(session, false, same, ref todayOk);
                confirmation.WitnessProofs[hash] = WitnessProof("I", session.Request.WitnessSalt, response.WitnessSalt, pair.Key);
                if (same) witnessOk++; witnessAll++;
            }
            _logger.LogInformation("[Handshake Security] Witness check with {Peer}: {Ok} of {All} third-node key(s) match ({Offered} offered).",
                session.PeerNodeId, witnessOk, witnessAll, session.WitnessPairs.Count);
        }

        EvaluateSession(session, todayOk);

        // 3. Mark completion Date if verification audits succeeded
        if (!session.Mismatch)
        {
            session.Handshaked = true;
            session.CompletedAt = DateTime.UtcNow;

            _logger.LogInformation("[Challenge Engine] Outgoing handshake successfully verified. CompletionDate set.");

            if (session.Confidence > 0)
            {
                _ratingService.Record(session.PeerNodeId, TrustEvent.Handshake, "double-blind challenge passed (outgoing)", session.Confidence);
            }
        }
        else
        {
            session.Handshaked = false;
            _logger.LogWarning("[Challenge Engine] Audit checks failed. Proceeding silently to prevent error leakage profile.");
            _ratingService.Record(session.PeerNodeId, TrustEvent.ChallengeFailed, "double-blind challenge failed (outgoing)");
        }
        // 3 Blindly process response provided envelopes (Solve challenges)
        confirmation.EvaluationResults = ProcessEnvelopes(response.Envelopes);
        session.ConfirmationExpectation = confirmation.EvaluationResults;

        // 4 generate responce envelopes 
        confirmation.RequestedSignatures = GenerateSignatureEnvelopes(response.RequestedDays, session.Request.Identity.GetNodeDataHash());
        
        if(!session.Mismatch)
            _todayRequestedDays.UnionWith(session.Response.RequestedDays);

        // send away
        return (confirmation, session.Handshaked);
    }


    /// <summary>
    /// STEP 4: Responder verifies HandshakeConfirmation.
    /// Overload targeting raw HandshakeConfirmation payload.
    /// </summary>
    public async Task<bool> ProcessChallengeConfirmation(HandshakeConfirmation confirmation)
    {
        _logger.LogInformation("[Challenge Engine] Step 4: Processing handshake confirmation from: {NodeId}", confirmation.NodeId);

        if (!_handshakeSessions.TryGetValue(confirmation.HandShakeId, out var session))
        {
            _logger.LogWarning("[Challenge Engine] Step 4: Handshake session {Id} not found.", confirmation.HandShakeId);
            return false;
        }
        session.Confirmation = confirmation;

        // 0 today's gate: the initiator's identity is correctly self-signed
        bool todayOk = IsIdentityGenuine(session.Request.Identity, session.PeerNodeId);

        foreach (var expectation in session.ConfirmationExpectation)
        {
            bool isToday = expectation.Key == session.TodayKey;
            bool? matched = confirmation.EvaluationResults.TryGetValue(expectation.Key, out var actualDecrypted)
                ? actualDecrypted.SequenceEqual(expectation.Value)
                : null;
            if (matched == null)
                _logger.LogWarning("[Challenge Engine] Initiator omitted expected envelope result. Day: {Key}", expectation.Key);
            else if (matched == false)
                _logger.LogWarning("[Challenge Engine] Initiator {NodeId} decrypted the envelope for {Day} wrongly.", session.PeerNodeId, expectation.Key);
            CountCheck(session, isToday, matched, ref todayOk);
        }

        // 2 verify signatures
        byte[] nodeIdentityHash = session.Request.Identity.GetNodeDataHash();
        foreach (var signatureDay in session.Response.RequestedDays)
        {
            bool isToday = signatureDay == session.TodayKey;
            bool? valid = VerifyDaySignature(signatureDay, isToday, session.Request.Identity, session.PeerNodeId,
                confirmation.RequestedSignatures, nodeIdentityHash);
            if (valid == null && !isToday && _archiveStore.GetHistoricalPeer(signatureDay, session.PeerNodeId) == null)
            {
                //we got some trash in our database, omit this
                _logger.LogWarning("[Handshake Security] Initiator {nodeId} is not found on {day}.", session.PeerNodeId, signatureDay);
                continue;
            }
            if (valid == null && confirmation.RequestedSignatures?.ContainsKey(signatureDay) != true)
                _logger.LogWarning("[Handshake Security] Initiator {nodeId} omited signature day {day}.", session.PeerNodeId, signatureDay);
            CountCheck(session, isToday, valid, ref todayOk);
        }

        // 3 witness check: the initiator's proofs for the picks we proved
        int witnessOk = 0;
        if (session.Request.WitnessSalt != null && session.Response.WitnessSalt != null)
        {
            foreach (var hash in session.WitnessPicks)
            {
                var pair = session.WitnessPairs[hash];
                bool? same = confirmation.WitnessProofs != null && confirmation.WitnessProofs.TryGetValue(hash, out var proof)
                    ? CryptographicOperations.FixedTimeEquals(proof, WitnessProof("I", session.Request.WitnessSalt, session.Response.WitnessSalt, pair.Key))
                    : null;
                if (same != null) ReportWitness(session, pair, same.Value);
                CountCheck(session, false, same, ref todayOk);
                if (same == true) witnessOk++;
            }
            _logger.LogInformation("[Handshake Security] Witness check with {Peer}: {Ok} of {All} third-node key(s) match.",
                session.PeerNodeId, witnessOk, session.WitnessPicks.Count);
        }

        EvaluateSession(session, todayOk);

        if (!session.Mismatch)
        {
            session.Handshaked = true;
            session.CompletedAt = DateTime.UtcNow;
            _logger.LogInformation("[Challenge Engine] Step 4: Handshake successfully handshaked on both sides.");
            if (session.Confidence > 0)
            {
                _ratingService.Record(confirmation.NodeId, TrustEvent.Handshake, "double-blind challenge passed (incoming)", session.Confidence);
            }

            _todayRequestedDays.UnionWith(session.Request.RequestedDays);

            return true;
        }

        session.Handshaked = false;
        _logger.LogWarning("[Challenge Engine] Handshake confirmation failed check. Proceeding silently to prevent error leakage profile.");
        _ratingService.Record(confirmation.NodeId, TrustEvent.ChallengeFailed, "double-blind challenge failed (incoming)");
        return false;
    }


    /// <summary>
    /// Witness pairs we can vouch for: (third node, day) where we hold that node's identity signed on that day (an
    /// identity from another day may carry a key from before a rotation), keyed by H(salt | node | day). Neither
    /// side of the handshake is a witness of itself.
    /// </summary>
    private Dictionary<string, (string Node, string Day, byte[] Key)> WitnessCandidates(byte[] salt, string peerNodeId, Random rng, int maxCount)
    {
        var result = new Dictionary<string, (string, string, byte[])>();
        string self = _identity.GetLocalNodeId();
        var pairs = new List<(string Node, string Day, byte[] Key)>();
        try
        {
            foreach (var node in _peerTracker.GetLastSeenNodes(PeerTracker.DefaultNodeComparer))
            {
                string? c = node?.Identity?.NodeId;
                if (string.IsNullOrEmpty(c) || c.Equals(self, StringComparison.OrdinalIgnoreCase) ||
                    c.Equals(peerNodeId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var day in _peerTracker.GetRecordedEpochsForNode(c).OrderByDescending(d => d, StringComparer.Ordinal).Take(14))
                {
                    var id = _archiveStore.GetHistoricalPeer(day, c)?.Identity;
                    if (id?.PublicEncryptionKey?.Length > 0 && id.SignatureTime.ToString("yyyy-MM-dd") == day)
                        pairs.Add((c, day, id.PublicEncryptionKey));
                }
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "[Challenge Engine] Witness candidates unavailable."); }

        foreach (var p in pairs.OrderBy(_ => rng.Next()).Take(maxCount))
            result[WitnessHash(salt, p.Node, p.Day)] = p;
        return result;
    }

    private static string WitnessHash(byte[] salt, string node, string day)
    {
        var data = new byte[salt.Length + System.Text.Encoding.UTF8.GetByteCount(node + "|" + day)];
        Buffer.BlockCopy(salt, 0, data, 0, salt.Length);
        System.Text.Encoding.UTF8.GetBytes(node + "|" + day, 0, node.Length + 1 + day.Length, data, salt.Length);
        return Convert.ToBase64String(SHA256.HashData(data));
    }

    /// <summary>Blind proof: HMAC keyed by role and both salts over the witness's encryption key of that day. The
    /// two roles give different values, so one side cannot echo the other's proof.</summary>
    private static byte[] WitnessProof(string role, byte[] saltI, byte[] saltR, byte[] witnessKey)
    {
        var key = new byte[1 + saltI.Length + saltR.Length];
        key[0] = (byte)role[0];
        Buffer.BlockCopy(saltI, 0, key, 1, saltI.Length);
        Buffer.BlockCopy(saltR, 0, key, 1 + saltI.Length, saltR.Length);
        return HMACSHA256.HashData(key, witnessKey);
    }

    /// <summary>A mismatch: one of us holds a different key for that node on that day - the peer, us, or the node
    /// itself equivocating. Counted in the handshake tally; the node itself is not charged here.</summary>
    private void ReportWitness(HandshakeSession session, (string Node, string Day, byte[] Key) pair, bool same)
    {
        if (same) return;
        _logger.LogWarning("[Handshake Security] Witness check with {Peer}: we hold different encryption keys for {Node} on {Day} (ours {KeyHash}).",
            session.PeerNodeId, pair.Node, pair.Day, Convert.ToHexString(SHA256.HashData(pair.Key))[..12]);
    }

    /// <summary>The identity is for the node we expect and is signed with its own verify key.</summary>
    private bool IsIdentityGenuine(PeerImmutableData? identity, string expectedNodeId)
    {
        if (identity == null || !string.Equals(identity.NodeId, expectedNodeId, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[Handshake Security] Peer presented an identity for {Got} instead of {Expected}.", identity?.NodeId, expectedNodeId);
            return false;
        }
        if (identity.PublicVerifyKey == null || identity.PublicVerifyKey.Length == 0 ||
            identity.Signature == null || identity.Signature.Length == 0 ||
            !SafeTestSignature(identity.GetNodeDataHash(), identity.PublicVerifyKey, identity.Signature))
        {
            _logger.LogWarning("[Handshake Security] Identity of {NodeId} is not correctly self-signed.", expectedNodeId);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Checks one day's signature over (nonce | identity hash). Today: against the verify key in the identity the peer just sent.
    /// Past days: against the key recorded in our consensus history. Null = signature missing or no key to check with.
    /// </summary>
    private bool? VerifyDaySignature(string day, bool isToday, PeerImmutableData identity, string peerNodeId,
        Dictionary<string, SignatureEnvelope> signatures, byte[] identityHash)
    {
        if (signatures == null || !signatures.TryGetValue(day, out var envelope) || envelope?.Nonce == null || envelope.Nonce.Length != 32)
            return null;

        var recorded = isToday ? null : _archiveStore.GetHistoricalPeer(day, peerNodeId)?.Identity;
        byte[]? verifyKey = isToday ? identity.PublicVerifyKey : recorded?.PublicVerifyKey;
        if (verifyKey == null || verifyKey.Length == 0) return null;

        byte[] signed = new byte[32 + identityHash.Length];
        Buffer.BlockCopy(envelope.Nonce, 0, signed, 0, 32);
        Buffer.BlockCopy(identityHash, 0, signed, 32, identityHash.Length);
        bool ok = SafeTestSignature(signed, verifyKey, envelope.Signature);
        // Our record "of that day" can hold the node's key from an earlier day (the day partition keeps the newest
        // identity we had then, which may not have rotated yet). A signature that fails against such a record says
        // nothing about the node: unknown, not failed.
        if (!ok && recorded != null && recorded.SignatureTime.ToString("yyyy-MM-dd") != day)
        {
            _logger.LogInformation("[Handshake Security] {NodeId}: our record for {Day} carries a key from {KeyDay}; that check is not counted.",
                peerNodeId, day, recorded.SignatureTime.ToString("yyyy-MM-dd"));
            return null;
        }
        if (!ok && !isToday && DateTime.TryParse(day, out var dayDate))
        {
            // The peer may not have rotated on that day (it signs a day without a key of its own with the newest
            // earlier key): a signature that verifies against one of its keys from the week before is not a failure
            for (int back = 1; back <= 7; back++)
            {
                var earlier = _archiveStore.GetHistoricalPeer(dayDate.AddDays(-back).ToString("yyyy-MM-dd"), peerNodeId)?.Identity;
                if (earlier?.PublicVerifyKey?.Length > 0 && SafeTestSignature(signed, earlier.PublicVerifyKey, envelope.Signature))
                {
                    _logger.LogInformation("[Handshake Security] {NodeId}: signature for {Day} is made with its key of an earlier day; that check is not counted.", peerNodeId, day);
                    return null;
                }
            }
            _logger.LogWarning("[Handshake Security] {NodeId}: signature for {Day} does not verify against our record of that day (key from {KeyDay}).",
                peerNodeId, day, recorded?.SignatureTime.ToString("yyyy-MM-dd"));
        }
        return ok;
    }

    // A malformed key or signature from a peer counts as a failed check, not an exception
    private static bool SafeTestSignature(byte[] data, byte[] publicKey, byte[]? signature)
    {
        if (signature == null || signature.Length == 0) return false;
        try { return P2PCrypto.TestSignature(data, publicKey, signature); }
        catch { return false; }
    }

    /// <summary>Today's checks feed the gate (any failure or omission fails it); past days feed the counters.</summary>
    private static void CountCheck(HandshakeSession session, bool isToday, bool? passed, ref bool todayOk)
    {
        if (isToday)
        {
            if (passed != true) todayOk = false;
            return;
        }

        if (passed == true) ++session.PassedChallenges;
        else if (passed == false) ++session.FailedChallenges;
        else ++session.UnknownChallenges;
    }

    /// <summary>
    /// Today's keys must pass. Confidence comes from past days only; with no shared history it's 0:
    /// the handshake is accepted (the peer proved today's keys) but brings no reputation.
    /// </summary>
    private void EvaluateSession(HandshakeSession session, bool todayOk)
    {
        int historicalChecks = session.PassedChallenges + session.FailedChallenges + session.UnknownChallenges;

        session.Confidence = historicalChecks > 0
            ? (double)(session.PassedChallenges - session.FailedChallenges) / historicalChecks
            : 0;

        // Each side asks only about days it has seen the other node, and answers only for days it holds a key for;
        // a day nobody could check (our record of it carries a key from before a rotation, or the peer has no key
        // for it) is no evidence either way. The handshake fails only when more checks came out wrong than right.
        int decided = session.PassedChallenges + session.FailedChallenges;
        session.Mismatch = !todayOk || session.FailedChallenges > session.PassedChallenges;

        if (todayOk && decided == 0)
        {
            _logger.LogInformation(historicalChecks == 0
                ? "[Challenge Engine] No shared history with {NodeId}: accepted on today's keys (no reputation change)."
                : "[Challenge Engine] No past day with {NodeId} could be checked here: accepted on today's keys (no reputation change).", session.PeerNodeId);
        }
        else if (!todayOk)
        {
            _logger.LogWarning("[Challenge Engine] {NodeId} failed today's key checks.", session.PeerNodeId);
        }
    }

    #endregion
    private void SendMessageRaw(string payload, RTCDataChannel channel)
    {
        if (channel.readyState == RTCDataChannelState.open)
        {
            channel.send(payload);
        }
    }

    /// <summary>
    /// Executes the simplified 3-step WebRTC signaling validation logic. 
    /// </summary>
    public async Task<bool> HandleHandshakeMessage(string nodeId, RTCDataChannel channel, P2PPacketEnvelope envelope)
    {
        try
        {
            if (envelope == null) return false;
            if (IsMisdirectedOrSelf(envelope)) return false;

            if (envelope.CommandType == "HandshakeRequest")
            {
                var requestPayload = JsonSerializer.Deserialize<HandshakeChallengeRequest>(envelope.SerializedPayload);
                if (requestPayload != null)
                {
                    // STEP 2: Process request (Bypasses signature verification to avoid blockades)
                    var responsePayload = ProcessChallengeRequestAsync(requestPayload);

                    var responseEnvelope = new P2PPacketEnvelope
                    {
                        SenderNodeId = _identity.GetLocalNodeId(),
                        TargetNodeId = nodeId,
                        CommandType = "HandshakeResponse",
                        SerializedPayload = JsonSerializer.Serialize(responsePayload),
                        Ttl = 1
                    };
                    SendMessageRaw(JsonSerializer.Serialize(responseEnvelope), channel);
                }
            }
            else
            if (envelope.CommandType == "HandshakeResponse")
            {
                var responsePayload = JsonSerializer.Deserialize<HandshakeChallengeResponse>(envelope.SerializedPayload);
                if (responsePayload != null)
                {
                    // STEP 2: Process request (Bypasses signature verification to avoid blockades)
                    var (confirmationPayload, handshaked) = await ProcessChallengeResponse(responsePayload);
                    
                    var responseEnvelope = new P2PPacketEnvelope
                    {
                        SenderNodeId = _identity.GetLocalNodeId(),
                        TargetNodeId = nodeId,
                        CommandType = "HandshakeConfirmation",
                        SerializedPayload = JsonSerializer.Serialize(confirmationPayload),
                        Ttl = 1
                    };
                    SendMessageRaw(JsonSerializer.Serialize(responseEnvelope), channel);
                    if (handshaked)
                    {
                        RegisterHandshakedNode(nodeId, responsePayload.HandShakeId);
                    }
                }
            }
            else if (envelope.CommandType == "HandshakeConfirmation")
            {
                var confirmationPayload = JsonSerializer.Deserialize<HandshakeConfirmation>(envelope.SerializedPayload);
                if (confirmationPayload != null)
                {
                    _logger.LogInformation("[Handshake] WebRTC final step confirmation established for inbound peer {NodeId}.", nodeId);

                    var handshaked = await ProcessChallengeConfirmation(confirmationPayload);
                    if (handshaked)
                    {
                        RegisterHandshakedNode(nodeId, confirmationPayload.HandShakeId);
                    }
                    return IsRecentlyHandshaked(nodeId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Handshake Execution] Live handshake flow dropped on node {NodeId}.", nodeId);
        }
        return false;
    }


    /// <summary>
    /// Executes the simplified 3-step HTTP signaling validation logic. 
    /// </summary>
    public async Task<string> HandleHandshakeMessage(HttpRequest request)
    {
        var envelope = await request.ReadFromJsonAsync<P2PPacketEnvelope>();
        if (envelope == null) return string.Empty;
        if (IsMisdirectedOrSelf(envelope)) return string.Empty;

        try
        {

            if (envelope.CommandType == "HandshakeRequest")
            {
                var requestPayload = JsonSerializer.Deserialize<HandshakeChallengeRequest>(envelope.SerializedPayload);
                if (requestPayload != null)
                {
                    // STEP 2: Process request (Bypasses signature verification to avoid blockades)
                    var responsePayload = ProcessChallengeRequestAsync(requestPayload);

                    var responseEnvelope = new P2PPacketEnvelope
                    {
                        SenderNodeId = _identity.NodeId,
                        TargetNodeId = requestPayload.Identity.NodeId,
                        CommandType = "HandshakeResponse",
                        SerializedPayload = JsonSerializer.Serialize(responsePayload),
                        Ttl = 1
                    };

                    return JsonSerializer.Serialize(responseEnvelope);
                }
            }
            else if (envelope.CommandType == "HandshakeConfirmation")
            {
                var confirmationPayload = JsonSerializer.Deserialize<HandshakeConfirmation>(envelope.SerializedPayload);
                if (confirmationPayload != null)
                {
                    _logger.LogInformation("[Handshake] WebRTC final step confirmation established for inbound peer {NodeId}.", confirmationPayload.NodeId);

                    if(await ProcessChallengeConfirmation(confirmationPayload) && IsRecentlyHandshaked(confirmationPayload.NodeId))
                    {
                        RegisterHandshakedNode(confirmationPayload.NodeId, confirmationPayload.HandShakeId);

                        return true.ToString();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Handshake Execution] Live handshake flow dropped on node {NodeId}.", envelope.SenderNodeId);
        }

        return string.Empty;
    }



    public void Dispose()
    {
        _cleanupTimer?.Dispose();
    }

    private void CleanExpiredChallenges()
    {
        var now = DateTime.UtcNow;

        var expiredKeys = _handshakeSessions.Where(kv => !kv.Value.Handshaked && (now - kv.Value.CreatedAt) > _challengeLifetime).Select(kv => kv.Key).ToList();
        foreach (var key in expiredKeys) _handshakeSessions.TryRemove(key, out _);
    }

    private void CleanStaleTokens(object? state)
    {
        var cleanNow = DateTime.UtcNow.AddSeconds(-_settings.CurrentValue.DefaultHandshakeTimeoutSeconds * 3);

        var sessions = _handshakeSessions.Values.Where(s => s.CompletedAt < cleanNow);
        foreach (var session in sessions)
        {
            _handshakeSessions.Remove(session.HandshakeId, out _);
            if (session.Request != null) _handshakeSessions.Remove(session.Request.HandShakeId, out _);
            // only if it is still the node's current handshake (a newer one may have replaced it)
            ((ICollection<KeyValuePair<string, HandshakeSession>>)_nodeHandshakes).Remove(new KeyValuePair<string, HandshakeSession>(session.PeerNodeId, session));

            if (!session.Handshaked)
            {
                InvokeOnHandshakeAuditFailed(session);
            }
        }

        var maxAllowed = _storageSettings.CurrentValue.RetainedHistoryEpochsCount;
        if (_todayRequestedDays.Count > maxAllowed)
        {
            var oldestDays = _todayRequestedDays
                .OrderBy(d => d, StringComparer.Ordinal)
                .Take(_todayRequestedDays.Count - maxAllowed)
                .ToHashSet();

            _todayRequestedDays.ExceptWith(oldestDays);
        }
    }

    public bool IsRecentlyHandshaked(string nodeId)
    {
        if(_nodeHandshakes.TryGetValue(nodeId, out var handshake)) {
            return handshake.Handshaked;
        }
        return false;
    }

    public async Task<Guid?> DoHttpConnectionChallenge(HttpClient httpClient, string nodeId, string targetEndpoint)
    {
        // STEP 1: Create request
        //"HandshakeRequest"
        HandshakeChallengeRequest handshakeReq = CreateHandshakeRequest(nodeId);
        P2PPacketEnvelope envelope = new P2PPacketEnvelope
        {
            SenderNodeId = _identity.NodeId,
            TargetNodeId = nodeId,
            CommandType = "HandshakeRequest",
            SerializedPayload = JsonSerializer.Serialize(handshakeReq),
            Ttl = 1
        };

        using var msg = new HttpRequestMessage(HttpMethod.Post, $"{targetEndpoint}/p2p/handshake/challenge") { Content = JsonContent.Create(envelope) };
        using var response = await httpClient.SendAsync(msg);
        if (response.IsSuccessStatusCode)
        {
            envelope = (await response.Content.ReadFromJsonAsync<P2PPacketEnvelope>())!;

            if (envelope == null) IsRecentlyHandshaked(nodeId);
            else
            if (envelope.CommandType == "HandshakeResponse")
            {
                var handshakeResponse = JsonSerializer.Deserialize<HandshakeChallengeResponse>(envelope.SerializedPayload);
                string? answeredAs = handshakeResponse?.Identity?.NodeId;
                if (handshakeResponse != null && !string.Equals(answeredAs, nodeId, StringComparison.OrdinalIgnoreCase))
                {
                    // The endpoint belongs to a different node (or to us: our own tunnel/LAN address listed for a peer)
                    _logger.LogWarning("[Challenge Engine] {Endpoint} answered as {Answered}, not {Expected}. Handshake dropped.",
                        targetEndpoint, string.Equals(answeredAs, _identity.NodeId, StringComparison.OrdinalIgnoreCase) ? "this node" : answeredAs, nodeId);
                    _handshakeSessions.TryRemove(handshakeReq.HandShakeId, out _);
                    _nodeHandshakes.TryRemove(nodeId, out _);
                    return null;
                }
                if (handshakeResponse != null)
                {
                    // STEP 2: Audit response (Checks decryption correctness, skips Signature 2 validation)
                    var (confirmation, handshaked) = await ProcessChallengeResponse(handshakeResponse);

                    envelope = new P2PPacketEnvelope
                    {
                        SenderNodeId = _identity.NodeId,
                        TargetNodeId = nodeId,
                        CommandType = "HandshakeConfirmation",
                        SerializedPayload = JsonSerializer.Serialize(confirmation),
                        Ttl = 1
                    };

                    // STEP 3: Initiator compiles HandshakeConfirmation
                    using var auditMsg = new HttpRequestMessage(HttpMethod.Post, $"{targetEndpoint}/p2p/handshake/challenge") { Content = JsonContent.Create(envelope) };
                    using var auditResult = await httpClient.SendAsync(auditMsg);

                    if (handshaked)
                    {
                        RegisterHandshakedNode(nodeId, handshakeResponse.HandShakeId);
                    }
                }
            }
        }

        if (IsRecentlyHandshaked(nodeId) && _nodeHandshakes.TryGetValue(nodeId, out var session))
        {
            return session.HandshakeId;
        }

        return null;
    }

    /// <summary>
    /// A handshake message from this node itself (we reached our own endpoint), or one addressed to a different node
    /// (the caller dialed us thinking we are someone else). Both are refused.
    /// </summary>
    private bool IsMisdirectedOrSelf(P2PPacketEnvelope envelope)
    {
        string self = _identity.NodeId;
        if (string.IsNullOrEmpty(self)) return false;

        if (string.Equals(envelope.SenderNodeId, self, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("[Challenge Engine] Refused a handshake from this node itself (own endpoint dialed).");
            return true;
        }
        if (!string.IsNullOrEmpty(envelope.TargetNodeId) && !string.Equals(envelope.TargetNodeId, self, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("[Challenge Engine] Refused a handshake addressed to {Target} (this node is {Self}).", envelope.TargetNodeId, self);
            return true;
        }
        return false;
    }
}