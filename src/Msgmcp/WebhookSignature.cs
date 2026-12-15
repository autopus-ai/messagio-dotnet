using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Msgmcp;

/// <summary>
/// Receiver-side verification of a head 106 webhook delivery, identical to the TypeScript and
/// Java SDKs. The signed content is "&lt;Msgmcp-Timestamp&gt;.&lt;raw body&gt;", HMAC-SHA256 keyed by
/// the UTF-8 bytes of the whole whsec_ secret; Msgmcp-Signature may carry several
/// comma-separated v1=&lt;64 lowercase hex&gt; entries and any matching v1 entry is accepted.
/// Everything that arrived with the request is untrusted, so Verify answers false and never
/// throws for it; only caller misuse (a malformed secret, a negative tolerance) throws a
/// validation failure. Verify over the raw received bytes, never re-serialised JSON.
/// </summary>
public static class WebhookSignature
{
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromSeconds(300);
    private const int MaximumHeader = 2048;
    private static readonly Regex Secret = new(@"^whsec_[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Timestamp = new(@"^[0-9]{1,12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Entry = new(@"^v1=[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    /// <summary>The body as received text; it is signed as its UTF-8 bytes.</summary>
    public static bool Verify(string payload, string? signatureHeader, string? timestampHeader, string secret,
        TimeSpan? tolerance = null, DateTimeOffset? now = null)
    {
        MsgmcpException.Require(payload is not null);
        return Verify(Encoding.UTF8.GetBytes(payload!), signatureHeader, timestampHeader, secret, tolerance, now);
    }

    /// <summary>A timestamp exactly the tolerance away from now, in either direction, is accepted.</summary>
    public static bool Verify(byte[] payload, string? signatureHeader, string? timestampHeader, string secret,
        TimeSpan? tolerance = null, DateTimeOffset? now = null)
    {
        // Configuration first, so a mis-copied secret is reported even for a forged request.
        MsgmcpException.Require(secret is not null && Secret.IsMatch(secret));
        var window = tolerance ?? DefaultTolerance;
        MsgmcpException.Require(window >= TimeSpan.Zero && payload is not null);
        if (timestampHeader is null || !Timestamp.IsMatch(timestampHeader)) return false;
        var candidates = Entries(signatureHeader);
        if (candidates.Count == 0) return false;
        var prefix = Encoding.ASCII.GetBytes(timestampHeader + ".");
        var signed = new byte[prefix.Length + payload!.Length];
        prefix.CopyTo(signed, 0);
        payload.CopyTo(signed, prefix.Length);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret!), signed);
        // The signature is checked even for a stale delivery so timing does not reveal which
        // of the two checks refused it.
        var matched = false;
        foreach (var candidate in candidates) matched |= CryptographicOperations.FixedTimeEquals(expected, candidate);
        var signedAt = long.Parse(timestampHeader, CultureInfo.InvariantCulture);
        var current = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        return matched && Math.Abs(current - signedAt) <= (long)window.TotalSeconds;
    }

    private static List<byte[]> Entries(string? header)
    {
        var entries = new List<byte[]>();
        if (header is null || header.Length > MaximumHeader) return entries;
        foreach (var raw in header.Split(','))
        {
            var entry = raw.Trim();
            if (Entry.IsMatch(entry)) entries.Add(Convert.FromHexString(entry.AsSpan(3)));
        }
        return entries;
    }
}
