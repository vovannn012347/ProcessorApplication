using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

using Microsoft.Extensions.Logging;

using SIPSorcery.Net;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// One browser connection: a WebRTC peer connection with one data channel ("http"). Each request frame from the
/// browser becomes a request to this node's own web server (loopback HTTP, so login, antiforgery, every module
/// works unchanged) and the response goes back as frames. Both directions use credit-based flow control
/// (RtcFrame.Window per stream), so a large download or upload never piles up in memory.
/// </summary>
internal sealed class BrowserRtcSession : IDisposable
{
    public const string ChannelLabel = "http";

    private readonly ILogger _logger;
    private readonly BrowserRtcBridge _bridge;
    private readonly ConcurrentDictionary<uint, RtcStream> _streams = new();
    private readonly object _sendLock = new();
    private RTCDataChannel? _dc;
    private bool _disposed;

    public Guid Id { get; } = Guid.NewGuid();
    public RTCPeerConnection Pc { get; }
    /// <summary>Host and scheme the browser used to reach us (tunnel host), sent on to the app as Host / X-Forwarded-Proto.</summary>
    public string Host { get; }
    public string Scheme { get; }
    public string? ClientIp { get; }
    public DateTime CreatedUtc { get; } = DateTime.UtcNow;
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? DisconnectedSinceUtc { get; set; }
    public bool IsChannelOpen => _dc?.readyState == RTCDataChannelState.open;
    public int ActiveStreams => _streams.Count;

    public BrowserRtcSession(RTCPeerConnection pc, BrowserRtcBridge bridge, string host, string scheme, string? clientIp, ILogger logger)
    {
        Pc = pc;
        _bridge = bridge;
        Host = host;
        Scheme = scheme;
        ClientIp = clientIp;
        _logger = logger;

        pc.ondatachannel += OnDataChannel;
    }

    private void OnDataChannel(RTCDataChannel dc)
    {
        if (dc.label != ChannelLabel)
        {
            _logger.LogDebug("[Browser RTC] Session {Id}: ignoring data channel '{Label}'.", Id, dc.label);
            return;
        }
        _dc = dc;
        dc.onmessage += OnMessage;
        dc.onclose += () =>
        {
            _logger.LogInformation("[Browser RTC] Session {Id}: data channel closed.", Id);
            CancelAll();
        };
        _logger.LogInformation("[Browser RTC] Session {Id}: data channel open ({Host}, client {Ip}).", Id, Host, ClientIp ?? "?");
    }

    private void OnMessage(RTCDataChannel dc, DataChannelPayloadProtocols protocol, byte[] data)
    {
        LastActivityUtc = DateTime.UtcNow;
        if (!RtcFrame.TryParse(data, out var type, out var id, out var payload)) return;

        try
        {
            switch (type)
            {
                case RtcFrame.Req:
                    StartRequest(id, payload);
                    break;
                case RtcFrame.ReqData:
                    if (_streams.TryGetValue(id, out var s1) && s1.RequestBody != null)
                        s1.RequestBody.Writer.TryWrite(payload.ToArray());
                    break;
                case RtcFrame.ReqEnd:
                    if (_streams.TryGetValue(id, out var s2)) s2.RequestBody?.Writer.TryComplete();
                    break;
                case RtcFrame.Win:
                    if (payload.Length >= 4 && _streams.TryGetValue(id, out var s3))
                        s3.AddCredit((int)BinaryPrimitives.ReadUInt32BigEndian(payload.Span));
                    break;
                case RtcFrame.Cancel:
                    if (_streams.TryRemove(id, out var s4)) s4.Cancel();
                    break;
                case RtcFrame.Ping:
                    Send(RtcFrame.Make(RtcFrame.Pong, id, payload.Span));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Browser RTC] Session {Id}: bad frame {Type} on stream {Stream}.", Id, type, id);
        }
    }

    private void StartRequest(uint id, ReadOnlyMemory<byte> payload)
    {
        var head = JsonSerializer.Deserialize<RequestHead>(payload.Span);
        if (head == null || string.IsNullOrEmpty(head.Method) || string.IsNullOrEmpty(head.Url)) { SendError(id, "bad request head"); return; }

        var stream = new RtcStream(id, head.HasBody);
        if (!_streams.TryAdd(id, stream)) { SendError(id, "stream id in use"); return; }

        _ = Task.Run(async () =>
        {
            try { await HandleRequestAsync(stream, head); }
            catch (OperationCanceledException) when (stream.Token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Browser RTC] Session {Id}: {Method} {Url} failed.", Id, head.Method, head.Url);
                SendError(id, ex.Message);
            }
            finally
            {
                _streams.TryRemove(id, out _);
                stream.Dispose();
            }
        });
    }

    private async Task HandleRequestAsync(RtcStream stream, RequestHead head)
    {
        // Only paths of this site: an absolute URL or "//host" would make the loopback client call somewhere else
        if (!head.Url.StartsWith("/") || head.Url.StartsWith("//") || head.Url.Contains('\\'))
        {
            SendError(stream.Id, "only paths of this site can be requested");
            return;
        }

        using var request = new HttpRequestMessage(new HttpMethod(head.Method), new Uri(_bridge.BaseUri, head.Url));
        if (stream.RequestBody != null)
        {
            request.Content = new StreamContent(new ChannelReadStream(stream.RequestBody.Reader,
                consumed => Send(RtcFrame.MakeWin(stream.Id, consumed))), RtcFrame.Chunk);
        }

        foreach (var pair in head.Headers ?? new List<string[]>())
        {
            if (pair == null || pair.Length < 2 || string.IsNullOrEmpty(pair[0])) continue;
            string name = pair[0];
            if (BrowserRtcBridge.IsDroppedRequestHeader(name)) continue;
            if (BrowserRtcBridge.IsContentHeader(name))
            {
                if (request.Content == null) continue;
                request.Content.Headers.TryAddWithoutValidation(name, pair[1]);
            }
            else request.Headers.TryAddWithoutValidation(name, pair[1]);
        }
        request.Headers.Host = Host;
        request.Headers.TryAddWithoutValidation(BrowserRtcBridge.BridgeHeader, _bridge.Secret);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", Scheme);
        if (!string.IsNullOrEmpty(ClientIp)) request.Headers.TryAddWithoutValidation("X-Forwarded-For", ClientIp);

        using var response = await _bridge.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stream.Token);

        var headers = new List<string[]>();
        AddHeaders(headers, response.Headers);
        AddHeaders(headers, response.Content.Headers);
        var resHead = JsonSerializer.SerializeToUtf8Bytes(new ResponseHead { Status = (int)response.StatusCode, Reason = response.ReasonPhrase, Headers = headers });
        Send(RtcFrame.Make(RtcFrame.Res, stream.Id, resHead));

        if (!string.Equals(head.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            await using var body = await response.Content.ReadAsStreamAsync(stream.Token);
            var buffer = new byte[RtcFrame.Chunk];
            int n;
            while ((n = await body.ReadAsync(buffer.AsMemory(0, buffer.Length), stream.Token)) > 0)
            {
                await stream.WaitCreditAsync(n);
                Send(RtcFrame.Make(RtcFrame.ResData, stream.Id, buffer.AsSpan(0, n)));
            }
        }
        Send(RtcFrame.Make(RtcFrame.ResEnd, stream.Id, ReadOnlySpan<byte>.Empty));
    }

    private static void AddHeaders(List<string[]> list, HttpHeaders headers)
    {
        foreach (var h in headers)
        {
            if (BrowserRtcBridge.IsDroppedResponseHeader(h.Key)) continue;
            foreach (var v in h.Value) list.Add(new[] { h.Key, v });
        }
    }

    private void SendError(uint id, string message)
    {
        try { Send(RtcFrame.Make(RtcFrame.Err, id, JsonSerializer.SerializeToUtf8Bytes(new { e = message }))); }
        catch { /* channel gone */ }
    }

    private void Send(byte[] frame)
    {
        var dc = _dc;
        if (dc == null || dc.readyState != RTCDataChannelState.open) throw new InvalidOperationException("The browser data channel is closed.");
        lock (_sendLock) dc.send(frame);
    }

    private void CancelAll()
    {
        foreach (var id in _streams.Keys.ToList())
            if (_streams.TryRemove(id, out var s)) s.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAll();
        try { _dc?.close(); } catch { }
        try { Pc.close(); } catch { }
        try { Pc.Dispose(); } catch { }
    }

    private sealed class RequestHead
    {
        [JsonPropertyName("m")] public string Method { get; set; } = "";
        [JsonPropertyName("u")] public string Url { get; set; } = "";
        [JsonPropertyName("h")] public List<string[]>? Headers { get; set; }
        [JsonPropertyName("b")] public bool HasBody { get; set; }
    }

    private sealed class ResponseHead
    {
        [JsonPropertyName("s")] public int Status { get; set; }
        [JsonPropertyName("r")] public string? Reason { get; set; }
        [JsonPropertyName("h")] public List<string[]> Headers { get; set; } = new();
    }
}

/// <summary>One request/response on the data channel.</summary>
internal sealed class RtcStream : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private long _credit = RtcFrame.Window;
    private TaskCompletionSource? _creditWaiter;

    public uint Id { get; }
    /// <summary>Request body chunks as they arrive (null: no body). The browser never sends more than our window.</summary>
    public Channel<byte[]>? RequestBody { get; }
    public CancellationToken Token => _cts.Token;

    public RtcStream(uint id, bool hasBody)
    {
        Id = id;
        if (hasBody) RequestBody = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    }

    public void AddCredit(int bytes)
    {
        TaskCompletionSource? waiter;
        lock (_lock)
        {
            _credit += bytes;
            waiter = _creditWaiter;
            _creditWaiter = null;
        }
        waiter?.TrySetResult();
    }

    /// <summary>Waits until the browser has room for <paramref name="bytes"/> more response bytes.</summary>
    public async Task WaitCreditAsync(int bytes)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (_credit >= bytes) { _credit -= bytes; return; }
                _creditWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _creditWaiter.Task;
            }
            await wait.WaitAsync(Token);
        }
    }

    public void Cancel()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        RequestBody?.Writer.TryComplete();
    }

    public void Dispose()
    {
        RequestBody?.Writer.TryComplete();
        _cts.Dispose();
    }
}

/// <summary>Read-only stream over request body chunks; reports each consumed chunk so the browser may send more.</summary>
internal sealed class ChannelReadStream : Stream
{
    private readonly ChannelReader<byte[]> _reader;
    private readonly Action<int> _onConsumed;
    private byte[]? _current;
    private int _offset;

    public ChannelReadStream(ChannelReader<byte[]> reader, Action<int> onConsumed)
    {
        _reader = reader;
        _onConsumed = onConsumed;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current == null || _offset >= _current.Length)
        {
            if (_current != null)
            {
                try { _onConsumed(_current.Length); } catch { /* channel closed: the read below ends the body */ }
                _current = null;
            }
            if (!await _reader.WaitToReadAsync(cancellationToken)) return 0;
            if (_reader.TryRead(out var next)) { _current = next; _offset = 0; }
        }
        int n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
