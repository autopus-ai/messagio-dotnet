using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using Map = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Msgmcp.Core;

/// <summary>A generated model: it writes itself as a JSON object tree.</summary>
public interface IWireModel
{
    /// <summary>The model as JSON: dictionaries, lists, strings, long, double, bool and null.</summary>
    Dictionary<string, object?> ToJson();
}

/// <summary>
/// Typed reads and writes for generated models. A read refuses any value that does not match the
/// declared shape (protocol "invalid_shape"); unknown members of a closed object are ignored,
/// members of an open object are kept. Writes are canonical compact JSON: two members of one
/// object that differ only by case are refused.
/// </summary>
internal static class Wire
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static readonly IReadOnlyDictionary<string, object?> Empty = new Dictionary<string, object?>();

    public static Map Obj(object? value) => value as Map ?? throw Shape();

    public static bool Has(Map o, string key) => o.ContainsKey(key);

    public static object? Required(Map o, string key) => o.TryGetValue(key, out var value) ? value : throw Shape();

    public static Map Extra(Map o, params string[] declared) =>
        o.Where(pair => Array.IndexOf(declared, pair.Key) < 0).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    public static string String(object? value) => value as string ?? throw Shape();

    public static long Long(object? value) => value is long number ? number : throw Shape();

    public static double Number(object? value) => value switch { long n => n, double d => d, _ => throw Shape() };

    public static bool Bool(object? value) => value is bool flag ? flag : throw Shape();

    public static object? Null(object? value) => value is null ? null : throw Shape();

    public static T Literal<T>(object? value, T expected) => Equals(value, expected) ? expected : throw Shape();

    public static string OneOf(object? value, params string[] values) =>
        value is string text && Array.IndexOf(values, text) >= 0 ? text : throw Shape();

    public static long OneOfLong(object? value, params long[] values) =>
        value is long number && Array.IndexOf(values, number) >= 0 ? number : throw Shape();

    public static IReadOnlyList<T> List<T>(object? value, Func<object?, T> read) =>
        value is List<object?> list ? list.Select(read).ToList() : throw Shape();

    public static IReadOnlyDictionary<string, T> Map<T>(object? value, Func<object?, T> read) =>
        Obj(value).ToDictionary(pair => pair.Key, pair => read(pair.Value), StringComparer.Ordinal);

    /// <summary>The first member read that accepts the value (union types).</summary>
    public static object? AnyOf(object? value, params Func<object?, object?>[] reads)
    {
        foreach (var read in reads)
        {
            try
            {
                return read(value);
            }
            catch (MsgmcpException)
            {
            }
        }
        throw Shape();
    }

    /// <summary>Untyped JSON (opaque in the contract), kept as decoded.</summary>
    public static object? Raw(object? value) => value;

    /// <summary>Declared members plus an open object's extra members; a case collision is refused.</summary>
    public static Dictionary<string, object?> Emit(Dictionary<string, object?> members, Map? extra = null)
    {
        foreach (var key in extra?.Keys ?? Enumerable.Empty<string>())
        {
            MsgmcpException.Require(!members.Keys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)));
            members[key] = extra![key];
        }
        return members;
    }

    /// <summary>Resolves models (and nested collections of them) into a plain JSON tree.</summary>
    public static object? Plain(object? value) => value switch
    {
        null or string or bool or long or double => value,
        int number => (long)number,
        IWireModel model => Plain(model.ToJson()),
        IDictionary map => map.Keys.Cast<object>().ToDictionary(k => (string)k, k => Plain(map[k]), StringComparer.Ordinal),
        IEnumerable list => list.Cast<object?>().Select(Plain).ToList(),
        _ => throw MsgmcpException.Validation(),
    };

    /// <summary>Canonical compact UTF-8 JSON of a value, a model or a tree.</summary>
    public static byte[] Encode(object? value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions)) Write(writer, Plain(value));
        return buffer.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string text:
                MsgmcpException.Require(StrictJson.Wellformed(text));
                writer.WriteStringValue(text);
                break;
            case bool flag: writer.WriteBooleanValue(flag); break;
            case long number: writer.WriteNumberValue(number); break;
            case double real:
                MsgmcpException.Require(double.IsFinite(real));
                writer.WriteNumberValue(real);
                break;
            case Dictionary<string, object?> map:
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                writer.WriteStartObject();
                foreach (var (key, item) in map)
                {
                    MsgmcpException.Require(seen.Add(key) && StrictJson.Wellformed(key));
                    writer.WritePropertyName(key);
                    Write(writer, item);
                }
                writer.WriteEndObject();
                break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list) Write(writer, item);
                writer.WriteEndArray();
                break;
            default: throw MsgmcpException.Validation();
        }
    }

    private static MsgmcpException Shape() => MsgmcpException.ProtocolError("invalid_shape");
}
