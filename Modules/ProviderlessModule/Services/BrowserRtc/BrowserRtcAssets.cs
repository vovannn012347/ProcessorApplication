using System.Text;
using System.Text.Json;

using ProviderlessModule.Configuration;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// The stub page, its script and service worker (embedded in this DLL). Served by <see cref="BrowserRtcMiddleware"/>
/// through the tunnel, and uploaded to a LAN relay, which serves the same files on the clinic's own port.
/// </summary>
public static class BrowserRtcAssets
{
    private static readonly Lazy<string> StubJsText = new(() => Read("BrowserRtc.stub.js"));
    private static readonly Lazy<string> ServiceWorkerText = new(() => Read("BrowserRtc.sw.js"));
    private static readonly Lazy<string> StubHtmlText = new(() => Read("BrowserRtc.stub.html"));
    private static readonly Lazy<string> VersionText = new(() =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(StubJsText.Value + ServiceWorkerText.Value)))[..12]);

    public static string StubJs => StubJsText.Value;
    public static string ServiceWorkerJs => ServiceWorkerText.Value;
    public static string Version => VersionText.Value;

    /// <summary>
    /// The stub page with its configuration filled in.
    /// </summary>
    /// <param name="extraStun">STUN servers in addition to the node's (a LAN relay's own STUN).</param>
    /// <param name="fallbackUrl">Where the browser goes if WebRTC can't connect (the node's own LAN address when the
    /// page came from a relay). Null: plain HTTP through the same address, if the settings allow it.</param>
    public static string StubHtml(BrowserRtcSettings cfg, IEnumerable<string>? extraStun = null, string? fallbackUrl = null)
    {
        var stun = (extraStun ?? Enumerable.Empty<string>()).Concat(cfg.StunServers ?? new List<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var config = JsonSerializer.Serialize(new
        {
            stun,
            fallback = cfg.AllowHttpFallback,
            fallbackUrl,
            timeout = Math.Clamp(cfg.ConnectTimeoutSeconds, 3, 60),
            // Plain HTTP through this address is limited (a relay's fallback goes to the node's own LAN address instead)
            plainLimit = fallbackUrl == null && cfg.PlainHttpLimit && cfg.PlainFreeMegabytes > 0
                ? new { mb = cfg.PlainFreeMegabytes, minutes = cfg.PlainWindowMinutes, kbps = cfg.PlainThrottledKBps }
                : null,
            v = Version,
        });
        // "</" can't end the script element from inside the JSON
        return StubHtmlText.Value
            .Replace("{{CONFIG}}", config.Replace("</", "<\\/"))
            .Replace("{{V}}", Version);
    }

    private static string Read(string name)
    {
        var asm = typeof(BrowserRtcAssets).Assembly;
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource {name} missing from {asm.GetName().Name}.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
