using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using ProviderlessModule.Services.Tunnel.Provisioning;

namespace ProviderlessModule.Services.Lan;

/// <summary>
/// Signs requests to the LAN relay and LAN registry with the node's provisioning key, same scheme as the Cloudflare
/// provisioning Worker: "PNODE-V1\n&lt;METHOD&gt;\n&lt;path&gt;\n&lt;unix seconds&gt;\n&lt;nonce&gt;\n&lt;hex sha256 of body&gt;".
/// The first node key to claim a clinic id there owns it.
/// </summary>
public static class PNodeSigner
{
    public static HttpRequestMessage Create(INodeProvisioningIdentity identity, HttpMethod method, Uri target, byte[]? body, string? joinKey)
    {
        body ??= Array.Empty<byte>();
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        string bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        string canonical = string.Join("\n", "PNODE-V1", method.Method.ToUpperInvariant(), target.AbsolutePath, timestamp, nonce, bodyHash);
        byte[] signature = identity.Sign(Encoding.UTF8.GetBytes(canonical));

        var request = new HttpRequestMessage(method, target);
        if (body.Length > 0 || method == HttpMethod.Post || method == HttpMethod.Put)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        request.Headers.Add("X-Node-Key", Convert.ToBase64String(identity.PublicKeySpki));
        request.Headers.Add("X-Timestamp", timestamp);
        request.Headers.Add("X-Nonce", nonce);
        request.Headers.Add("X-Signature", Convert.ToBase64String(signature));
        if (!string.IsNullOrEmpty(joinKey)) request.Headers.Add("X-Join-Key", joinKey);
        return request;
    }

    /// <summary>
    /// HTTP client for a LAN service that uses its own certificate authority (relay.py / registry.py).
    /// With <paramref name="caFingerprint"/> (SHA-256 of the CA certificate, as shown on the relay's start page) the
    /// chain must end in that CA; without it any certificate is accepted (the requests are signed either way).
    /// </summary>
    public static HttpClient CreateClient(string? caFingerprint, TimeSpan timeout)
    {
        string? pin = string.IsNullOrWhiteSpace(caFingerprint) ? null : caFingerprint.Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
                {
                    if (errors == SslPolicyErrors.None) return true;     // a certificate the OS already trusts
                    if (pin == null) return true;
                    if (chain == null) return false;
                    foreach (var element in chain.ChainElements)
                    {
                        string fp = Convert.ToHexString(SHA256.HashData(element.Certificate.RawData));
                        if (fp == pin) return true;
                    }
                    return false;
                }
            }
        };
        return new HttpClient(handler) { Timeout = timeout };
    }
}
