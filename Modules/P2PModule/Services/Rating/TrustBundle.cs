using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace P2PModule.Services.Rating;

/// <summary>
/// A node's own evidence about the nodes it knows, signed with its day key. Passed on from neighbour to neighbour
/// unchanged (relays cannot alter or invent it), so a node's observations reach the whole network, and each receiver
/// weighs them by the trust it has in the origin: its own evidence, or a chain of other signed bundles leading to it.
/// Only the newest bundle per origin is kept, so passing it along several paths never counts it twice.
/// </summary>
public class TrustBundle
{
    public string Origin { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public byte[] VerifyKey { get; set; } = Array.Empty<byte>();
    public List<TrustReportItem> Items { get; set; } = new();
    public byte[] Signature { get; set; } = Array.Empty<byte>();

    /// <summary>What is signed: origin, time and every item, in a fixed order and number format.</summary>
    public byte[] ContentHash()
    {
        var sb = new StringBuilder("PTRUST-V1|").Append(Origin).Append('|').Append(CreatedUtc.Ticks).Append('|')
            .Append(Convert.ToBase64String(VerifyKey));
        foreach (var i in Items.OrderBy(i => i.NodeId, StringComparer.Ordinal))
        {
            sb.Append('|').Append(i.NodeId).Append(':')
              .Append(i.For.ToString("R", CultureInfo.InvariantCulture)).Append(':')
              .Append(i.Against.ToString("R", CultureInfo.InvariantCulture)).Append(':')
              .Append(i.Trap.ToString("R", CultureInfo.InvariantCulture));
            // Reasons are signed too (appended only when present, so bundles without them hash as before)
            if (i.Reasons != null)
                foreach (var r in i.Reasons)
                    sb.Append("|R:").Append(r.Kind).Append(':').Append(r.Count).Append(':')
                      .Append(r.Weight.ToString("R", CultureInfo.InvariantCulture)).Append(':')
                      .Append(r.First).Append(':').Append(r.Last).Append(':').Append(r.Text)
                      .Append(string.IsNullOrEmpty(r.Proof) ? "" : ":P" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(r.Proof))));
        }
        return SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    }
}
