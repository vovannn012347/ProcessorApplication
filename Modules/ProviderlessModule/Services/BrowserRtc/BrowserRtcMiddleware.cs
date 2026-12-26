using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using ProviderlessModule.Configuration;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// Serves the WebRTC stub instead of the app's page for top-level page requests (by default only on the tunnel
/// host), the stub's script and service worker under /__pa/, and the offer endpoint. Requests that come back in
/// over a browser data channel (loopback, with the bridge secret) pass through untouched.
/// </summary>
public sealed class BrowserRtcMiddleware
{
    public const string Prefix = "/__pa";
    /// <summary>Session cookie set by "?pa=http": this browser uses the app over plain HTTP (escape hatch).</summary>
    public const string PlainCookie = "pa_mode";
    /// <summary>Set by the stub in fallback mode, for browsers that send no Sec-Fetch-Dest (its frame must get the app).</summary>
    public const string FrameCookie = "pa_frame";

    private readonly RequestDelegate _next;
    private readonly BrowserRtcService _rtc;
    private readonly IOptionsMonitor<BrowserRtcSettings> _settings;
    private readonly PortalState _portal;
    private readonly PlainHttpLimiter _limiter;
    private readonly ILogger<BrowserRtcMiddleware> _logger;

    public BrowserRtcMiddleware(RequestDelegate next, BrowserRtcService rtc, IOptionsMonitor<BrowserRtcSettings> settings,
        PortalState portal, PlainHttpLimiter limiter, ILogger<BrowserRtcMiddleware> logger)
    {
        _next = next;
        _rtc = rtc;
        _settings = settings;
        _portal = portal;
        _limiter = limiter;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var req = ctx.Request;

        // A request that came in over a browser data channel carries this run's random secret (it never leaves the
        // process except on the loopback connection). The address can't be checked: the forwarded-headers
        // middleware has already replaced it with the browser's.
        if (req.Headers.TryGetValue(BrowserRtcBridge.BridgeHeader, out var bridgeValue))
        {
            bool genuine = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(bridgeValue.ToString()), Encoding.ASCII.GetBytes(_rtc.BridgeSecret));
            req.Headers.Remove(BrowserRtcBridge.BridgeHeader);
            if (genuine)
            {
                ctx.Items["pa.bridge"] = true;
                await _next(ctx);
                return;
            }
        }

        if (req.Path.StartsWithSegments(Prefix, out var rest))
        {
            await ServeOwnAsync(ctx, rest.Value ?? "");
            return;
        }

        if (ShouldServeStub(ctx))
        {
            await ServeStubAsync(ctx);
            return;
        }

        // Plain HTTP through the tunnel (not over the direct channel) uses up the free allowance
        if (_limiter.Enabled && IsTunnelHost(req.Host.Host) && !req.Path.StartsWithSegments("/api"))
        {
            await _limiter.RunLimitedAsync(ctx, ClientIp(ctx), _next);
            return;
        }

        await _next(ctx);
    }

    private bool IsTunnelHost(string host) =>
        Uri.TryCreate(_portal.CurrentTunnelUrl, UriKind.Absolute, out var tunnel) &&
        string.Equals(tunnel.Host, host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Through cloudflared the connection comes from loopback; the browser's address is in its headers.</summary>
    private static string ClientIp(HttpContext ctx) =>
        ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault()
        ?? ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim()
        ?? ctx.Connection.RemoteIpAddress?.ToString()
        ?? "?";

    private bool ShouldServeStub(HttpContext ctx)
    {
        var cfg = _settings.CurrentValue;
        var req = ctx.Request;
        if (!cfg.Enabled || !HttpMethods.IsGet(req.Method)) return false;

        // Escape hatch: ?pa=http on any page = this browser session uses plain HTTP
        if (string.Equals(req.Query["pa"], "http", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Cookies.Append(PlainCookie, "http", new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = req.IsHttps });
            return false;
        }
        if (req.Cookies.ContainsKey(PlainCookie)) return false;

        // Top-level page loads only. Frames, scripts, images and fetches go to the app (inside the stub they are
        // answered over the data channel by the service worker anyway).
        string dest = req.Headers["Sec-Fetch-Dest"].ToString();
        if (dest.Length > 0)
        {
            if (!dest.Equals("document", StringComparison.OrdinalIgnoreCase)) return false;
        }
        else
        {
            // Older browsers without fetch metadata: an HTML page request that is not the stub's own fallback frame
            if (!req.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)) return false;
            if (req.Cookies.ContainsKey(FrameCookie)) return false;
            if (req.Headers.ContainsKey("X-Requested-With")) return false;
        }

        // The node's own reachability self-check calls the tunnel URL
        if (req.Path.StartsWithSegments("/api")) return false;

        string host = req.Host.Host;
        switch ((cfg.Scope ?? "tunnel").Trim().ToLowerInvariant())
        {
            case "all":
                return true;
            case "remote":
                return !IsLoopbackHost(host);
            default:
                return IsTunnelHost(host);
        }
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    private async Task ServeStubAsync(HttpContext ctx)
    {
        string html = BrowserRtcAssets.StubHtml(_settings.CurrentValue, _rtc.ExtraStun);

        var res = ctx.Response;
        res.StatusCode = 200;
        res.ContentType = "text/html; charset=utf-8";
        res.Headers.CacheControl = "no-store";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["Referrer-Policy"] = "same-origin";
        await res.WriteAsync(html);
    }

    private async Task ServeOwnAsync(HttpContext ctx, string path)
    {
        var res = ctx.Response;
        switch (path)
        {
            case "/stub.js":
                res.ContentType = "application/javascript; charset=utf-8";
                res.Headers.CacheControl = "no-cache";
                await res.WriteAsync(BrowserRtcAssets.StubJs);
                return;

            case "/sw.js":
                res.ContentType = "application/javascript; charset=utf-8";
                res.Headers.CacheControl = "no-cache";
                // The worker lives under /__pa/ but must control the whole site
                res.Headers["Service-Worker-Allowed"] = "/";
                await res.WriteAsync(BrowserRtcAssets.ServiceWorkerJs);
                return;

            case "/offer":
                await HandleOfferAsync(ctx);
                return;

            case "/ping":
                // The stub checks the node is reachable before it starts a new connection attempt
                res.Headers.CacheControl = "no-store";
                res.StatusCode = StatusCodes.Status204NoContent;
                return;

            case "/quota":
                // What is left of this browser's free plain HTTP (shown by the stub's switch)
                res.Headers.CacheControl = "no-store";
                await res.WriteAsJsonAsync(_limiter.Peek(ClientIp(ctx)) with
                {
                    Limited = _limiter.Enabled && IsTunnelHost(ctx.Request.Host.Host)
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                return;

            default:
                res.StatusCode = 404;
                return;
        }
    }

    private async Task HandleOfferAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsPost(req.Method)) { res.StatusCode = 405; return; }
        if (req.ContentLength is long len && len > 64 * 1024) { res.StatusCode = 413; return; }

        OfferBody? body;
        try { body = await JsonSerializer.DeserializeAsync<OfferBody>(req.Body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ctx.RequestAborted); }
        catch (JsonException) { body = null; }
        if (string.IsNullOrWhiteSpace(body?.Sdp) || body.Sdp.Length > 64 * 1024)
        {
            res.StatusCode = 400;
            await res.WriteAsJsonAsync(new { error = "No offer." });
            return;
        }

        string clientIp = ClientIp(ctx);
        string scheme = req.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? req.Scheme;

        var result = await _rtc.AnswerAsync(body.Sdp, req.Host.Value, scheme, clientIp, ctx.RequestAborted);
        res.StatusCode = result.Status;
        if (result.Sdp != null) await res.WriteAsJsonAsync(new { sdp = result.Sdp });
        else await res.WriteAsJsonAsync(new { error = result.Error });
    }

    private sealed class OfferBody
    {
        public string? Sdp { get; set; }
    }
}
