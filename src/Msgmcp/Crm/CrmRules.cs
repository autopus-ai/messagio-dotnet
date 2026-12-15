using System;
using System.Collections.Generic;
using System.Globalization;

namespace Msgmcp.Crm;

/// <summary>The server's verdict on one item timestamp.</summary>
internal sealed record ClockOutcome(string Outcome, string? Timestamp, bool Adjusted);

/// <summary>Request cuts: item positions per request, and positions too large for any request.</summary>
internal sealed record SplitResult(List<List<int>> Chunks, List<int> Oversize);

/// <summary>
/// The contract's clock-skew window and in-order batch cutting, shared by every SDK through
/// contracts/v1/crm-vectors (clock-skew.json and split.json).
/// </summary>
internal static class CrmRules
{
    internal static string Format(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal static long Millis(string timestamp) =>
        DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds();

    internal static ClockOutcome AdjustClock(string receivedAt, string? sentAt, string timestamp)
    {
        long received = Millis(receivedAt), occurred = Millis(timestamp);
        var adjusted = false;
        if (sentAt is not null)
        {
            var offset = received - Millis(sentAt);
            if (Math.Abs(offset) > 60_000)
            {
                occurred += offset;
                adjusted = true;
            }
        }
        if (occurred < received - 2_592_000_000L) return new ClockOutcome("too_old", null, adjusted);
        if (occurred > received + 600_000) return new ClockOutcome("clamped", Format(DateTimeOffset.FromUnixTimeMilliseconds(received)), true);
        return new ClockOutcome("accepted", Format(DateTimeOffset.FromUnixTimeMilliseconds(occurred)), adjusted);
    }

    /// <summary>Greedy in-order cutting: overhead plus every item plus one comma per item after the first.</summary>
    internal static SplitResult Split(IReadOnlyList<int> sizes, int maxItems, int maxBytes, int overhead)
    {
        var chunks = new List<List<int>>();
        var oversize = new List<int>();
        var current = new List<int>();
        long used = overhead;
        for (var index = 0; index < sizes.Count; index++)
        {
            var size = sizes[index];
            if ((long)overhead + size > maxBytes)
            {
                oversize.Add(index);
                continue;
            }
            if (current.Count == maxItems || used + (current.Count == 0 ? size : size + 1) > maxBytes)
            {
                chunks.Add(current);
                current = [];
                used = overhead;
            }
            used += current.Count == 0 ? size : size + 1;
            current.Add(index);
        }
        if (current.Count > 0) chunks.Add(current);
        return new SplitResult(chunks, oversize);
    }
}
