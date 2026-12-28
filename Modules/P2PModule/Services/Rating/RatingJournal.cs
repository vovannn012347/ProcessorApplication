using System.Text.Json;

using Microsoft.Extensions.Logging;

namespace P2PModule.Services.Rating;

/// <summary>
/// Rating journal under &lt;DataStoragePath&gt;/rating_journal:
/// - today.jsonl: every change today (time, node, kind, reason, from whom, Δr, Δs, rating before/after, b/d/u);
/// - when the day changes, it becomes days/&lt;date&gt;.json: per node only the end-of-day snapshot (rating, b, d, u, r, s)
///   and counts by kind and of sign changes (crossings of 0), without who reported what; then today.jsonl is deleted.
/// With KeepFullJournal (test bench) the detailed file of each day is kept as days/&lt;date&gt;.jsonl as well.
/// </summary>
internal sealed class RatingJournal
{
    private readonly Func<string?> _dir;
    private readonly Func<bool> _keepFull;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private string? _day;

    public RatingJournal(Func<string?> dataStoragePath, Func<bool> keepFull, ILogger logger)
    {
        _dir = dataStoragePath;
        _keepFull = keepFull;
        _logger = logger;
    }

    public void Write(string nodeId, string kind, string reason, string? from, double dFor, double dAgainst, double before, double after, TrustOpinion now)
    {
        try
        {
            string dir = Path.Combine(_dir() ?? "./Module_Data/P2P", "rating_journal");
            string today = P2PTime.UtcNow.ToString("yyyy-MM-dd");
            lock (_lock)
            {
                Directory.CreateDirectory(dir);
                string todayFile = Path.Combine(dir, "today.jsonl");
                if (_day == null) _day = ReadDay(todayFile) ?? today;
                if (_day != today)
                {
                    CloseDay(dir, todayFile, _day);
                    _day = today;
                }
                var line = new Dictionary<string, object?>
                {
                    ["t"] = P2PTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    ["rt"] = P2PTime.IsVirtual ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") : null,
                    ["node"] = nodeId,
                    ["kind"] = kind,
                    ["reason"] = reason,
                    ["from"] = from,
                    ["dr"] = Math.Round(dFor, 3),
                    ["ds"] = Math.Round(dAgainst, 3),
                    ["before"] = Math.Round(before, 2),
                    ["after"] = Math.Round(after, 2),
                    ["b"] = Math.Round(now.Belief, 4),
                    ["d"] = Math.Round(now.Disbelief, 4),
                    ["u"] = Math.Round(now.Uncertainty, 4),
                    ["r"] = Math.Round(now.For, 3),
                    ["s"] = Math.Round(now.Against, 3),
                };
                File.AppendAllText(todayFile, JsonSerializer.Serialize(line) + "\n");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Rating] Journal write failed.");
        }
    }

    private static string? ReadDay(string todayFile)
    {
        try
        {
            if (!File.Exists(todayFile)) return null;
            using var reader = new StreamReader(todayFile);
            string? first = reader.ReadLine();
            if (string.IsNullOrEmpty(first)) return null;
            using var doc = JsonDocument.Parse(first);
            return doc.RootElement.GetProperty("t").GetString()?[..10];
        }
        catch { return null; }
    }

    private void CloseDay(string dir, string todayFile, string day)
    {
        if (!File.Exists(todayFile)) return;
        string daysDir = Path.Combine(dir, "days");
        Directory.CreateDirectory(daysDir);

        var last = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var kinds = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var crossings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in File.ReadLines(todayFile))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            try
            {
                var e = JsonDocument.Parse(text).RootElement.Clone();
                string node = e.GetProperty("node").GetString() ?? "";
                string kind = e.GetProperty("kind").GetString() ?? "";
                last[node] = e;
                if (!kinds.TryGetValue(node, out var k)) kinds[node] = k = new Dictionary<string, int>();
                k[kind] = k.TryGetValue(kind, out var n) ? n + 1 : 1;
                double b = e.GetProperty("before").GetDouble(), a = e.GetProperty("after").GetDouble();
                if (Math.Sign(b) != Math.Sign(a) && (b < 0 || a < 0)) crossings[node] = crossings.TryGetValue(node, out var c) ? c + 1 : 1;
            }
            catch { }
        }

        var snapshot = last.ToDictionary(kv => kv.Key, kv => (object)new
        {
            rating = kv.Value.GetProperty("after").GetDouble(),
            b = kv.Value.GetProperty("b").GetDouble(),
            d = kv.Value.GetProperty("d").GetDouble(),
            u = kv.Value.GetProperty("u").GetDouble(),
            r = kv.Value.GetProperty("r").GetDouble(),
            s = kv.Value.GetProperty("s").GetDouble(),
            events = kinds.TryGetValue(kv.Key, out var k) ? k : new Dictionary<string, int>(),
            zeroCrossings = crossings.TryGetValue(kv.Key, out var c) ? c : 0,
        });
        File.WriteAllText(Path.Combine(daysDir, $"{day}.json"),
            JsonSerializer.Serialize(new { day, nodes = snapshot }, new JsonSerializerOptions { WriteIndented = true }));

        if (_keepFull()) File.Copy(todayFile, Path.Combine(daysDir, $"{day}.jsonl"), overwrite: true);
        File.Delete(todayFile);
    }
}
