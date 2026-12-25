using System.Collections.Concurrent;
using System.Diagnostics;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

using ProviderlessModule.Configuration;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// Free allowance for plain HTTP through the tunnel (not over the direct WebRTC channel). Each browser address gets
/// <see cref="BrowserRtcSettings.PlainFreeMegabytes"/> that refill over <see cref="BrowserRtcSettings.PlainWindowMinutes"/>;
/// once used up, its responses are paced to <see cref="BrowserRtcSettings.PlainThrottledKBps"/> in total until the
/// allowance refills. The direct channel is never limited.
/// </summary>
public sealed class PlainHttpLimiter
{
    private readonly IOptionsMonitor<BrowserRtcSettings> _settings;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new();
    private long _lastSweep = Stopwatch.GetTimestamp();

    public PlainHttpLimiter(IOptionsMonitor<BrowserRtcSettings> settings) => _settings = settings;

    public bool Enabled => _settings.CurrentValue.PlainHttpLimit && _settings.CurrentValue.PlainFreeMegabytes > 0;

    private double Capacity => Math.Max(0.1, _settings.CurrentValue.PlainFreeMegabytes) * 1024 * 1024;
    private double RefillPerSecond => Capacity / (Math.Max(1, _settings.CurrentValue.PlainWindowMinutes) * 60);
    private double ThrottledPerSecond => Math.Max(1, _settings.CurrentValue.PlainThrottledKBps) * 1024.0;

    public sealed record Quota(bool Limited, double FreeMb, double LeftMb, bool Throttled, int ThrottledKBps, double WindowMinutes);

    public Quota Peek(string key)
    {
        var cfg = _settings.CurrentValue;
        if (!Enabled) return new Quota(false, 0, 0, false, 0, 0);
        double left = 0;
        bool throttled = false;
        if (_buckets.TryGetValue(key, out var b))
        {
            lock (b) { Refill(b); left = b.Tokens; throttled = b.Tokens < 64 * 1024 || b.PaceUntil > Stopwatch.GetTimestamp(); }
        }
        else left = Capacity;
        return new Quota(true, Math.Round(cfg.PlainFreeMegabytes, 1), Math.Round(Math.Max(0, left) / 1048576, 1), throttled,
            cfg.PlainThrottledKBps, cfg.PlainWindowMinutes);
    }

    /// <summary>Counts bytes without waiting (request bodies): uses up the allowance, may go below zero.</summary>
    public void Charge(string key, long bytes)
    {
        if (bytes <= 0) return;
        var b = Get(key);
        lock (b) { Refill(b); b.Tokens = Math.Max(-Capacity, b.Tokens - bytes); }
    }

    /// <summary>Takes bytes from the allowance; once it is used up, waits so the browser gets the throttled rate in total.</summary>
    public Task ConsumeAsync(string key, int bytes, CancellationToken ct)
    {
        if (bytes <= 0) return Task.CompletedTask;
        var b = Get(key);
        TimeSpan wait;
        lock (b)
        {
            Refill(b);
            if (b.Tokens >= bytes) { b.Tokens -= bytes; return Task.CompletedTask; }
            // Used up: all of this browser's responses share one pace
            long now = Stopwatch.GetTimestamp();
            long start = Math.Max(now, b.PaceUntil);
            b.PaceUntil = start + (long)(bytes / ThrottledPerSecond * Stopwatch.Frequency);
            wait = TimeSpan.FromSeconds((double)(b.PaceUntil - now) / Stopwatch.Frequency);
        }
        return wait > TimeSpan.Zero ? Task.Delay(wait, ct) : Task.CompletedTask;
    }

    private Bucket Get(string key)
    {
        SweepSometimes();
        return _buckets.GetOrAdd(key, _ => new Bucket { Tokens = Capacity, Last = Stopwatch.GetTimestamp() });
    }

    private void Refill(Bucket b)
    {
        long now = Stopwatch.GetTimestamp();
        double secs = (double)(now - b.Last) / Stopwatch.Frequency;
        b.Last = now;
        b.Tokens = Math.Min(Capacity, b.Tokens + secs * RefillPerSecond);
    }

    private void SweepSometimes()
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastSweep);
        if (now - last < Stopwatch.Frequency * 300 || Interlocked.CompareExchange(ref _lastSweep, now, last) != last) return;
        foreach (var (key, b) in _buckets)
        {
            lock (b)
            {
                Refill(b);
                if (b.Tokens >= Capacity && b.PaceUntil < now) _buckets.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Runs the rest of the pipeline with this browser's response body going through the allowance.</summary>
    public async Task RunLimitedAsync(HttpContext ctx, string key, RequestDelegate next)
    {
        Charge(key, ctx.Request.ContentLength ?? 0);
        var original = ctx.Features.Get<IHttpResponseBodyFeature>()!;
        var limited = new StreamResponseBodyFeature(new LimitedStream(original.Stream, this, key, ctx.RequestAborted), original);
        ctx.Features.Set<IHttpResponseBodyFeature>(limited);
        try
        {
            await next(ctx);
            await limited.CompleteAsync();
        }
        finally
        {
            ctx.Features.Set(original);
        }
    }

    private sealed class Bucket
    {
        public double Tokens;
        public long Last;
        public long PaceUntil;
    }

    /// <summary>Response body stream that asks the limiter before each piece.</summary>
    private sealed class LimitedStream : Stream
    {
        private const int Piece = 16 * 1024;
        private readonly Stream _inner;
        private readonly PlainHttpLimiter _limiter;
        private readonly string _key;
        private readonly CancellationToken _aborted;

        public LimitedStream(Stream inner, PlainHttpLimiter limiter, string key, CancellationToken aborted)
        {
            _inner = inner; _limiter = limiter; _key = key; _aborted = aborted;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _aborted);
            for (int off = 0; off < buffer.Length; off += Piece)
            {
                var part = buffer.Slice(off, Math.Min(Piece, buffer.Length - off));
                await _limiter.ConsumeAsync(_key, part.Length, linked.Token);
                await _inner.WriteAsync(part, linked.Token);
                // Paced: push each piece out instead of letting the server buffer it
                if (_limiter._buckets.TryGetValue(_key, out var b) && b.PaceUntil > Stopwatch.GetTimestamp())
                    await _inner.FlushAsync(linked.Token);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override void Flush() => _inner.Flush();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
