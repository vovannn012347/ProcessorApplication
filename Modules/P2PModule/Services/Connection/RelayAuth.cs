using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

using P2PModule.Infrastructure;
using P2PModule.Models.Network;

namespace P2PModule.Services.Connection;

/// <summary>
/// Origin signatures on relayed packets, and a replay window. A relay could rewrite a relayed packet's sender (the
/// destination then believed another node sent it) or replay an old one; with the origin's signature over the header
/// and payload hash, and each message id accepted once within the window, it can only drop or delay them.
/// </summary>
public static class RelayAuth
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<Guid, DateTime> _seen = new();

    private static byte[] Hash(P2PPacketEnvelope e) => SHA256.HashData(Encoding.UTF8.GetBytes(
        $"RELAY-V1|{e.MessageId}|{e.SenderNodeId}|{e.TargetNodeId}|{e.CommandType}|{e.CreatedUtc.Ticks}|" +
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(e.SerializedPayload ?? string.Empty)))));

    public static void Sign(P2PPacketEnvelope e, byte[] verifyKey, byte[] privateSignatureKey)
    {
        e.CreatedUtc = DateTime.UtcNow;
        e.OriginVerifyKey = verifyKey;
        e.OriginSignature = P2PCrypto.SignData(Hash(e), privateSignatureKey);
    }

    public enum Check { Valid, Unsigned, Bad, Replay, Stale }

    /// <summary>
    /// Valid: signed by the key we know for the sender (or, when we know none / it rotated, by the key it carries -
    /// the handshake that follows proves the identity). Bad: the signature fails, or it carries a key other than the
    /// one we know for that sender today and that key does not verify. Replay / Stale: seen before / outside the window.
    /// </summary>
    public static Check Verify(P2PPacketEnvelope e, byte[]? knownSenderKey)
    {
        if (e.OriginSignature == null || e.OriginSignature.Length == 0 || e.OriginVerifyKey == null || e.OriginVerifyKey.Length == 0)
            return Check.Unsigned;
        var age = DateTime.UtcNow - e.CreatedUtc;
        if (age > Window || age < -Window) return Check.Stale;
        bool ok;
        try { ok = P2PCrypto.TestSignature(Hash(e), e.OriginVerifyKey, e.OriginSignature); } catch { ok = false; }
        if (!ok) return Check.Bad;
        if (knownSenderKey != null && knownSenderKey.Length > 0 && !knownSenderKey.AsSpan().SequenceEqual(e.OriginVerifyKey))
        {
            // Signed by another key than the one we know for this sender: either its daily key changed since, or a relay
            // re-signed it under the sender's name. Accepted only as "unproven" - the WebRTC handshake decides identity.
            if (!Remember(e)) return Check.Replay;
            return Check.Unsigned;
        }
        return Remember(e) ? Check.Valid : Check.Replay;
    }

    private static bool Remember(P2PPacketEnvelope e)
    {
        var now = DateTime.UtcNow;
        if (_seen.Count > 5000)
            foreach (var kv in _seen) if (now - kv.Value > Window + Window) _seen.TryRemove(kv.Key, out _);
        return _seen.TryAdd(e.MessageId, now);
    }
}
