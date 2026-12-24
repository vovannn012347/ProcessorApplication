using System.Net;
using System.Net.Security;
using System.Security.Cryptography;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// Loopback HTTP client into this node's own web server, used for requests that arrive over browser data channels.
/// Requests carry <see cref="BridgeHeader"/> with a per-run secret, so the stub middleware passes them through.
/// </summary>
internal sealed class BrowserRtcBridge : IDisposable
{
    public const string BridgeHeader = "X-PA-Bridge";

    public Uri BaseUri { get; }
    public HttpClient Client { get; }
    public string Secret { get; }

    public BrowserRtcBridge(Uri baseUri, string secret)
    {
        BaseUri = baseUri;
        Secret = secret;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,          // redirects go back to the browser as they are
            UseCookies = false,                 // cookies come from the browser's jar on every request
            AutomaticDecompression = DecompressionMethods.None,
            UseProxy = false,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                // Only ever our own loopback address (https binding with a dev / self-signed certificate)
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        Client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }; // server-sent events stay open
    }

    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static readonly HashSet<string> DroppedRequest = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer",
        // a synthesized response in the browser is never decompressed: ask for plain bodies
        "Accept-Encoding",
        BridgeHeader, "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "Forwarded",
        "CF-Connecting-IP", "Cookie2",
    };

    private static readonly HashSet<string> DroppedResponse = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Trailer", "Content-Encoding",
        "Strict-Transport-Security", "Alt-Svc",
    };

    private static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Disposition", "Content-Language", "Content-Location", "Content-MD5", "Content-Range",
        "Content-Encoding", "Content-Length", "Expires", "Last-Modified", "Allow",
    };

    public static bool IsDroppedRequestHeader(string name) => DroppedRequest.Contains(name) || name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase) && name.StartsWith("Sec-WebSocket", StringComparison.OrdinalIgnoreCase);
    public static bool IsDroppedResponseHeader(string name) => DroppedResponse.Contains(name);
    public static bool IsContentHeader(string name) => ContentHeaders.Contains(name);

    public void Dispose() => Client.Dispose();
}
