using System.Buffers.Binary;

namespace ProviderlessModule.Services.BrowserRtc;

/// <summary>
/// Wire format of the browser data channel ("http"). Every message is binary:
/// [1 byte type][4 bytes stream id, big endian][payload]. Several requests run at once, each on its own stream id
/// (chosen by the browser). The same constants are in Resources/BrowserRtc/stub.js.
/// </summary>
internal static class RtcFrame
{
    /// <summary>Request head, JSON {m: method, u: path+query, h: [[name, value]...], b: has body}.</summary>
    public const byte Req = 1;
    public const byte ReqData = 2;
    public const byte ReqEnd = 3;
    /// <summary>Response head, JSON {s: status, h: [[name, value]...]}.</summary>
    public const byte Res = 4;
    public const byte ResData = 5;
    public const byte ResEnd = 6;
    /// <summary>The stream failed, JSON {e: message}.</summary>
    public const byte Err = 7;
    /// <summary>Stop this stream (either side).</summary>
    public const byte Cancel = 8;
    /// <summary>Credit: the sender consumed N more bytes of this stream (4-byte payload). Flow control.</summary>
    public const byte Win = 9;
    public const byte Ping = 10;
    public const byte Pong = 11;

    /// <summary>Bytes a side may send on one stream before the other side reports them consumed.</summary>
    public const int Window = 256 * 1024;
    /// <summary>Body bytes per data frame.</summary>
    public const int Chunk = 16 * 1024;

    public static byte[] Make(byte type, uint id, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[5 + payload.Length];
        frame[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), id);
        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    public static byte[] MakeWin(uint id, int bytes)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(n, (uint)bytes);
        return Make(Win, id, n);
    }

    public static bool TryParse(byte[] data, out byte type, out uint id, out ReadOnlyMemory<byte> payload)
    {
        type = 0; id = 0; payload = default;
        if (data == null || data.Length < 5) return false;
        type = data[0];
        id = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(1, 4));
        payload = data.AsMemory(5);
        return true;
    }
}
