using SIPSorcery.Net;

namespace P2PModule.Services.Connection;

/// <summary>
/// Which ICE candidate pair a WebRTC link actually uses: host (same network), srflx (through NAT via STUN) or relay
/// (TURN). Read by reflection, because SIPSorcery keeps the nominated pair on its ICE channel; null when unknown.
/// For the NAT test: only links between machines on different networks tell whether NAT was crossed.
/// </summary>
public static class IceInfo
{
    public static string? Describe(RTCPeerConnection? pc)
    {
        if (pc == null) return null;
        try
        {
            var channel = pc.GetType().GetMethod("GetRtpChannel", Type.EmptyTypes)?.Invoke(pc, null);
            var entry = channel?.GetType().GetProperty("NominatedEntry")?.GetValue(channel);
            if (entry == null) return null;
            object? Member(object o, string name) =>
                (object?)o.GetType().GetProperty(name)?.GetValue(o) ?? o.GetType().GetField(name)?.GetValue(o);
            var local = Member(entry, "LocalCandidate") ?? Member(entry, "localCandidate");
            var remote = Member(entry, "RemoteCandidate") ?? Member(entry, "remoteCandidate");
            string Kind(object? c) => c == null ? "?" : (Member(c, "type")?.ToString() ?? "?");
            string Addr(object? c) => c == null ? "" : $"{Member(c, "address")}:{Member(c, "port")}";
            return $"{Kind(local)}->{Kind(remote)} {Addr(remote)}".Trim();
        }
        catch { return null; }
    }
}
