namespace ProviderlessModule.Configuration;

/// <summary>
/// Browser access over WebRTC. A browser that opens the node through the tunnel gets a small stub page; the stub
/// opens a WebRTC data channel straight to the node, and a service worker sends every request of the app through
/// it. The tunnel then carries only the stub and the connection setup, not the pages and data.
/// </summary>
public class BrowserRtcSettings
{
    /// <summary>Serve the stub (and accept WebRTC browser connections) at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Which page requests get the stub:
    /// "tunnel" (default) - only requests that came in on the current tunnel URL's host;
    /// "remote" - every request except from this computer (localhost);
    /// "all" - every top-level page request.
    /// </summary>
    public string Scope { get; set; } = "tunnel";

    /// <summary>
    /// When WebRTC can't be set up (strict NAT, no TURN), the stub loads the app over plain HTTP through the tunnel
    /// and shows that the connection is not direct. Off: the stub shows an error instead.
    /// </summary>
    public bool AllowHttpFallback { get; set; } = true;

    /// <summary>STUN servers handed to the browser and used by the node for its side (no TURN by design).</summary>
    public List<string> StunServers { get; set; } = new() { "stun:stun.cloudflare.com:3478", "stun:stun.l.google.com:19302" };

    /// <summary>Browser connections open at the same time (each is one tab, or several tabs sharing one).</summary>
    public int MaxSessions { get; set; } = 16;

    /// <summary>How long the node waits for its own ICE candidates (STUN answers) before it answers an offer.</summary>
    public int IceGatherTimeoutMs { get; set; } = 2500;

    /// <summary>Seconds the browser waits for the data channel to open before it falls back (or shows an error).</summary>
    public int ConnectTimeoutSeconds { get; set; } = 12;

    /// <summary>
    /// Limit plain HTTP through the tunnel (fallback or chosen by the user with the switch at the bottom of the page).
    /// It costs tunnel traffic; the direct WebRTC connection is never limited.
    /// </summary>
    public bool PlainHttpLimit { get; set; } = true;

    /// <summary>Free plain HTTP per browser address, refilled over <see cref="PlainWindowMinutes"/>.</summary>
    public double PlainFreeMegabytes { get; set; } = 50;

    /// <summary>Minutes over which the free allowance refills completely.</summary>
    public double PlainWindowMinutes { get; set; } = 60;

    /// <summary>Speed once the free allowance is used up, in kilobytes per second (all of that browser's requests together).</summary>
    public int PlainThrottledKBps { get; set; } = 16;
}
