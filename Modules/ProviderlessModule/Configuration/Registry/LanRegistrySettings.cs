using System.ComponentModel.DataAnnotations;

using ProviderlessModule.Infrastructure.Interfaces;

namespace ProviderlessModule.Configuration.Registry;

/// <summary>
/// LAN registry (Tools/lan-relay/registry.py): clinic id -> this node's current address, encrypted with the clinic's
/// shared secret (same entry as the GitHub registry). For clinic networks without internet.
/// </summary>
public class LanRegistrySettings : IRegistrySettings
{
    public string ProviderKey => RegistryProviderType.Lan;
    public string ProviderName => "LAN registry";
    public string SettingsViewPath => "~/Views/Providerless/Settings/_Settings_Reg_lan.cshtml";

    [Display(Name = "Registry URL")]
    public string RegistryUrl { get; set; } = string.Empty;

    /// <summary>Only if the registry has a join_key set.</summary>
    public string JoinKey { get; set; } = string.Empty;

    /// <summary>SHA-256 fingerprint of the registry's CA certificate. Empty: any certificate is accepted.</summary>
    public string CaFingerprint { get; set; } = string.Empty;

    /// <summary>Rewrite the entry at least this often even if the address did not change (keeps the claim alive).</summary>
    public double ForceUpdateIntervalHours { get; set; } = 24;
}
