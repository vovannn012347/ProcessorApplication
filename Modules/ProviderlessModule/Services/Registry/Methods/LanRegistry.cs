using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ProviderlessModule.Code;
using ProviderlessModule.Configuration;
using ProviderlessModule.Configuration.Registry;
using ProviderlessModule.Infrastructure.Interfaces;
using ProviderlessModule.Services.Lan;
using ProviderlessModule.Services.Tunnel.Provisioning;

namespace ProviderlessModule.Services.Registry.Methods;

/// <summary>
/// Writes this node's address to a LAN registry (Tools/lan-relay/registry.py), encrypted with the clinic's shared
/// secret. Writes are signed with the node's provisioning key; the first key to write a clinic id owns it.
/// The QR code points to the registry's resolver page: https://&lt;registry&gt;/#&lt;alias&gt;:&lt;secret&gt;.
/// </summary>
public sealed class LanRegistry : IUrlRegistry, IDisposable
{
    private readonly IOptionsMonitor<LanRegistrySettings> _settings;
    private readonly ILocalDataProvider _localData;
    private readonly INodeProvisioningIdentity _identity;
    private readonly ILogger<LanRegistry> _logger;
    private HttpClient? _http;
    private string? _httpPin;
    private bool _active;
    private volatile string? _registeredUrl;
    private DateTime _lastWriteUtc;

    public LanRegistry(IOptionsMonitor<LanRegistrySettings> settings, ILocalDataProvider localData,
        INodeProvisioningIdentity identity, ILogger<LanRegistry> logger)
    {
        _settings = settings;
        _localData = localData;
        _identity = identity;
        _logger = logger;
    }

    public string Provider => RegistryProviderType.Lan;
    public bool IsActive { get => _active; set => _active = value; }
    public string? RegisteredUrl => _registeredUrl;

    private Uri BaseUri
    {
        get
        {
            var raw = _settings.CurrentValue.RegistryUrl?.Trim();
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
                throw new InvalidOperationException("LAN registry selected but its URL is not set (e.g. https://192.168.1.5:8444).");
            return new Uri(u.GetLeftPart(UriPartial.Authority) + "/");
        }
    }

    private HttpClient Http
    {
        get
        {
            string pin = _settings.CurrentValue.CaFingerprint ?? "";
            if (_http == null || _httpPin != pin)
            {
                _http?.Dispose();
                _http = PNodeSigner.CreateClient(pin, TimeSpan.FromSeconds(20));
                _httpPin = pin;
            }
            return _http;
        }
    }

    public async Task RegisterAccessAsync(string tunnelUrl, CancellationToken ct)
    {
        var cfg = _settings.CurrentValue;
        string alias = _localData.GetRegistryAlias();
        string secret = _localData.GetSharedSecret();
        var entryUri = new Uri(BaseUri, $"/v1/entries/{alias}");

        // Read first: no write when the registry already holds this address and the claim is fresh
        using (var get = await Http.GetAsync(entryUri, ct))
        {
            if (get.IsSuccessStatusCode)
            {
                var entry = JsonSerializer.Deserialize<Entry>(await get.Content.ReadAsStringAsync(ct));
                string current = SimpleCrypto.Decrypt(entry?.Url ?? "", secret);
                _registeredUrl = string.IsNullOrEmpty(current) ? null : current;
                bool fresh = DateTime.UtcNow - _lastWriteUtc < TimeSpan.FromHours(Math.Max(1, cfg.ForceUpdateIntervalHours));
                if (current == tunnelUrl && fresh) { _active = true; return; }
            }
            else if (get.StatusCode != HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException($"LAN registry answered {(int)get.StatusCode} when reading the entry.");
            }
        }

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { url = SimpleCrypto.Encrypt(tunnelUrl, secret) });
        using var put = PNodeSigner.Create(_identity, HttpMethod.Put, entryUri, body, cfg.JoinKey);
        using var response = await Http.SendAsync(put, ct);
        if (!response.IsSuccessStatusCode)
        {
            string text = await response.Content.ReadAsStringAsync(ct);
            _active = false;
            throw new InvalidOperationException($"LAN registry refused the entry ({(int)response.StatusCode}): {text}");
        }
        _registeredUrl = tunnelUrl;
        _lastWriteUtc = DateTime.UtcNow;
        _active = true;
        _logger.LogInformation("[LAN registry] Entry {Alias} now points to {Url}.", alias, tunnelUrl);
    }

    public string GetQrDiscoveryUrl() => $"{BaseUri}#{_localData.GetRegistryAlias()}:{_localData.GetSharedSecret()}";

    public string? GetRegistryEntryUrl()
    {
        try { return new Uri(BaseUri, $"/v1/entries/{_localData.GetRegistryAlias()}").ToString(); }
        catch { return null; }
    }

    public void Dispose() => _http?.Dispose();

    private sealed class Entry
    {
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("updated")] public string? Updated { get; set; }
    }
}
