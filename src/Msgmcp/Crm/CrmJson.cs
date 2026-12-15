using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Msgmcp.Crm;

/// <summary>
/// Compact JSON in the byte form of JavaScript's JSON.stringify. The contract measures
/// properties, context and batch bodies in UTF-8 bytes of exactly that form, and identity token
/// claims must be byte-identical to every other SDK's. Values are null, bool, string, numbers,
/// dictionaries keyed by string (objects) and other enumerables (arrays).
/// </summary>
internal static class CrmJson
{
    internal static string Write(object? value)
    {
        var output = new StringBuilder();
        Write(value, output);
        return output.ToString();
    }

    internal static int Bytes(object? value) => Encoding.UTF8.GetByteCount(Write(value));

    internal static bool Finite(object? value) => value switch
    {
        double d => double.IsFinite(d),
        float f => float.IsFinite(f),
        byte or sbyte or short or ushort or int or uint or long or ulong or decimal => true,
        _ => false,
    };

    /// <summary>The entries behind an object value, or null when the value is not an object.</summary>
    internal static List<KeyValuePair<string, object?>>? Entries(object? value)
    {
        if (value is IEnumerable<KeyValuePair<string, object?>> pairs) return new List<KeyValuePair<string, object?>>(pairs);
        if (value is not IDictionary dictionary) return null;
        var entries = new List<KeyValuePair<string, object?>>();
        foreach (DictionaryEntry entry in dictionary)
        {
            if (entry.Key is not string key) return null;
            entries.Add(new KeyValuePair<string, object?>(key, entry.Value));
        }
        return entries;
    }

    internal static IList<object?>? Items(object? value)
    {
        if (value is string || Entries(value) is not null || value is not IEnumerable enumerable) return null;
        var items = new List<object?>();
        foreach (var item in enumerable) items.Add(item);
        return items;
    }

    private static void Write(object? value, StringBuilder output)
    {
        switch (value)
        {
            case null:
                output.Append("null");
                return;
            case bool b:
                output.Append(b ? "true" : "false");
                return;
            case string s:
                Text(s, output);
                return;
            case double or float:
                Number(Convert.ToDouble(value, CultureInfo.InvariantCulture), output);
                return;
            case decimal m:
                var text = m.ToString(CultureInfo.InvariantCulture);
                output.Append(text.Contains('.', StringComparison.Ordinal) ? text.TrimEnd('0').TrimEnd('.') : text);
                return;
        }
        if (Finite(value))
        {
            output.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            return;
        }
        if (Entries(value) is { } entries)
        {
            output.Append('{');
            for (var i = 0; i < entries.Count; i++)
            {
                if (i > 0) output.Append(',');
                Text(entries[i].Key, output);
                output.Append(':');
                Write(entries[i].Value, output);
            }
            output.Append('}');
            return;
        }
        if (Items(value) is { } items)
        {
            output.Append('[');
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0) output.Append(',');
                Write(items[i], output);
            }
            output.Append(']');
            return;
        }
        throw MsgmcpException.Validation();
    }

    // An integral double prints without a fraction, as JavaScript does; a non-finite one has no
    // JSON form and is refused.
    private static void Number(double d, StringBuilder output)
    {
        if (!double.IsFinite(d)) throw MsgmcpException.Validation();
        if (d == Math.Floor(d) && Math.Abs(d) < 1e15) output.Append(((long)d).ToString(CultureInfo.InvariantCulture));
        else output.Append(d.ToString("R", CultureInfo.InvariantCulture).Replace("E+", "e+", StringComparison.Ordinal).Replace("E-", "e-", StringComparison.Ordinal));
    }

    private static void Text(string s, StringBuilder output)
    {
        output.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                default:
                    if (c < 0x20) output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else output.Append(c);
                    break;
            }
        }
        output.Append('"');
    }
}
