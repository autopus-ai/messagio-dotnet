using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Msgmcp.Core;

/// <summary>
/// Strict bounded JSON decoding for answers: valid UTF-8 only, no duplicate members, bounded
/// container depth and value count. Objects become ordered string-keyed dictionaries, arrays
/// lists, integers long. Parse (the CRM ingest client) refuses fractions; ParseBounded
/// (generated operations) reads them as double. Any violation is a protocol failure naming the
/// rule (duplicate_key, depth_exceeded, token_limit, invalid_json).
/// </summary>
internal static class StrictJson
{
    private const int DefaultDepth = 64;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Decode(byte[] bytes)
    {
        try
        {
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw MsgmcpException.ProtocolError("invalid_json");
        }
    }

    internal static object? Parse(string text) => Read(text, DefaultDepth, int.MaxValue, false);

    /// <summary>Objects and arrays count one level each; every value counts one token.</summary>
    internal static object? ParseBounded(string text, int maxDepth, int maxTokens) => Read(text, maxDepth, maxTokens, true);

    private static object? Read(string text, int maxDepth, int maxTokens, bool fractions)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            Scan(bytes, maxDepth, maxTokens);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = maxDepth + 1 });
            return Convert(document.RootElement, fractions);
        }
        catch (JsonException)
        {
            throw MsgmcpException.ProtocolError("invalid_json");
        }
        catch (InvalidOperationException)
        {
            throw MsgmcpException.ProtocolError("invalid_json");
        }
    }

    // Counts depth and values before the document is built, so the refusal names its rule.
    private static void Scan(byte[] bytes, int maxDepth, int maxTokens)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = int.MaxValue / 2 });
        var tokens = 0;
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.EndObject or JsonTokenType.EndArray) continue;
            if (++tokens > maxTokens) throw MsgmcpException.ProtocolError("token_limit");
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && reader.CurrentDepth + 1 > maxDepth)
                throw MsgmcpException.ProtocolError("depth_exceeded");
        }
    }

    private static object? Convert(JsonElement element, bool fractions)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!Wellformed(property.Name)) throw MsgmcpException.ProtocolError("invalid_json");
                    if (!map.TryAdd(property.Name, Convert(property.Value, fractions))) throw MsgmcpException.ProtocolError("duplicate_key");
                }
                return map;
            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray()) list.Add(Convert(item, fractions));
                return list;
            case JsonValueKind.String:
                var text = element.GetString()!;
                if (!Wellformed(text)) throw MsgmcpException.ProtocolError("invalid_json");
                return text;
            case JsonValueKind.Number:
                var raw = element.GetRawText();
                var integral = !raw.Contains('.', StringComparison.Ordinal) && !raw.Contains('e', StringComparison.OrdinalIgnoreCase);
                if (integral && element.TryGetInt64(out var number)) return number;
                if (fractions && !integral && element.TryGetDouble(out var real) && double.IsFinite(real)) return real;
                throw MsgmcpException.ProtocolError("invalid_json");
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    /// <summary>True when the text holds no lone surrogate (an escaped \ud800 decodes to one).</summary>
    internal static bool Wellformed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (++i >= text.Length || !char.IsLowSurrogate(text[i])) return false;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return false;
            }
        }
        return true;
    }
}
