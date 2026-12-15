using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Msgmcp.Core;

/// <summary>
/// Operation-independent request parameter rules: visible bounded tokens, path segments that
/// cannot change the path or authority, UTF-8 text bounds, RFC 3339 instants, query and body
/// encoding. Generated operations build on these; nothing here knows a route.
/// </summary>
internal static class Params
{
    private static readonly Regex VisibleText = new(@"^[!-~]+\z", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static void Visible(string? value, int max) =>
        MsgmcpException.Require(value is not null && value.Length <= max && VisibleText.IsMatch(value));

    /// <summary>One path segment: visible, bounded and unable to change the path or the authority.</summary>
    internal static string Segment(string value)
    {
        Visible(value, 128);
        MsgmcpException.Require(value is not ("." or "..") && value.IndexOfAny(['\\', '/', '?', '#', '%']) < 0);
        return Uri.EscapeDataString(value);
    }

    internal static void Text(string? value, int maxBytes, bool required) =>
        MsgmcpException.Require(value is not null && (!required || value.Length > 0) && StrictJson.Wellformed(value)
            && Encoding.UTF8.GetByteCount(value) <= maxBytes);

    /// <summary>Compact UTF-8 JSON; non-ASCII text is written as-is.</summary>
    internal static byte[] Encode(object value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);

    /// <summary>RFC 3339 UTC with the fraction trimmed, as the server echoes it.</summary>
    internal static string Time(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var fraction = utc.ToString("fffffff", CultureInfo.InvariantCulture).TrimEnd('0');
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + (fraction.Length == 0 ? "" : "." + fraction) + "Z";
    }

    internal static string Query(Dictionary<string, string> values) => values.Count == 0 ? ""
        : "?" + string.Join("&", values.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
}
