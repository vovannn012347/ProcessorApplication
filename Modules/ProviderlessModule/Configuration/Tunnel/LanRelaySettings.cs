using System.ComponentModel.DataAnnotations;

using ProviderlessModule.Infrastructure.Interfaces;

namespace ProviderlessModule.Configuration.Tunnel;

/// <summary>
/// LAN relay (Tools/lan-relay/relay.py on a Raspberry Pi or any machine with a fixed LAN address): STUN and WebRTC
/// connection setup inside the clinic network. Browsers open https://&lt;relay&gt;:&lt;clinic port&gt;/ and connect straight
/// to this node over WebRTC; the relay never carries pages.
/// </summary>
public class LanRelaySettings : ITunnelSettings
{
    public string ProviderKey => TunnelProviderType.LanRelay;
    public string ProviderName => "LAN relay";
    public string SettingsViewPath => "~/Views/Providerless/Settings/_Settings_Tun_lanrelay.cshtml";

    [Display(Name = "Relay URL")]
    public string RelayUrl { get; set; } = string.Empty;

    /// <summary>Only if the relay has a join_key set.</summary>
    public string JoinKey { get; set; } = string.Empty;

    /// <summary>SHA-256 fingerprint of the relay's CA certificate (shown on the relay's start page). Empty: any certificate is accepted.</summary>
    public string CaFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// This node's own address on the LAN, where browsers go if WebRTC can't connect (e.g. http://192.168.1.20:5000).
    /// Empty: worked out from the network interfaces, if the web server listens on the LAN at all.
    /// </summary>
    public string DirectUrl { get; set; } = string.Empty;

    /// <summary>UDP port of the relay's STUN server.</summary>
    public int RelayStunPort { get; set; } = 3478;

    /// <summary>Idle connections kept open to the relay for browsers (tunnel mode). A browser opens up to ~6 at once.</summary>
    public int PoolSize { get; set; } = 8;
}
