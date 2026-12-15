using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Msgmcp.Crm;

/// <summary>
/// Local item checks in the contract's x-rejection-precedence order, so an item this client
/// refuses carries exactly the code the server would answer. contracts/v1/crm-vectors pins every
/// rule; the server stays authoritative.
/// </summary>
internal static class CrmValidation
{
    internal static readonly Regex UserId = new(@"^[^\x00-\x1f\x7f]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EventNamePattern = new(@"^[a-z][a-z0-9_.:]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SixDigits = new("[0-9]{6}", RegexOptions.CultureInvariant);
    private static readonly Regex EventId = new(@"^[!-~]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AnonymousId = new(@"^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Timestamp = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,3})?Z\z", RegexOptions.CultureInvariant);
    private static readonly Regex PropertyKey = new(@"^[A-Za-z0-9_.:-]{1,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex TraitKey = new(@"^[a-z][a-z0-9_]{0,39}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Pii = new("(^|[_.:-])(phone|mobile|tel|email|mail|rrn|jumin|ssn|card|password|passwd)([_.:-]|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Dictionary<string, string[]> Keys = new()
    {
        ["track"] = ["type", "event_id", "event", "anonymous_id", "user_id", "timestamp", "properties", "context"],
        ["identify"] = ["type", "event_id", "anonymous_id", "user_id", "timestamp", "traits", "consent", "context"],
    };
    private static readonly Dictionary<string, string[]> ContextFields = new()
    {
        ["library"] = ["name", "version"], ["app"] = ["id", "version", "build"], ["os"] = ["name", "version"],
    };

    internal static bool EventName(object? name) => name is string s && EventNamePattern.IsMatch(s) && !SixDigits.IsMatch(s);

    internal static bool PiiHint(string key) => Pii.IsMatch(key);

    private static int Points(string text) => text.EnumerateRunes().Count();

    private static bool Scalar(object? value) => value is null or bool or string || CrmJson.Finite(value);

    // Depth counts the properties object as 1 and each nested container as one more level.
    private static bool Property(object? value, int depth)
    {
        if (value is string s) return Encoding.UTF8.GetByteCount(s) <= 1024;
        if (Scalar(value)) return true;
        if (depth >= 2) return false;
        if (CrmJson.Entries(value) is { } map) return Object(map, depth + 1);
        return CrmJson.Items(value) is { } list && list.Count <= 64 && list.All(item => Property(item, depth + 1));
    }

    private static bool Object(List<KeyValuePair<string, object?>> map, int depth) =>
        map.Count <= 64 && map.All(e => PropertyKey.IsMatch(e.Key) && Property(e.Value, depth));

    private static string? Properties(object? value)
    {
        if (CrmJson.Entries(value) is not { } map || !Object(map, 1)) return "properties_invalid";
        return CrmJson.Bytes(value) > 8192 ? "properties_too_large" : null;
    }

    // A secret key's identify may carry traits.email (a non-empty string, or null to remove the
    // address) where the email channel runs; a publishable key's is reserved
    // (x-semantics.email_trait).
    private static string? Traits(object? value, bool secret)
    {
        if (CrmJson.Entries(value) is not { } map || map.Count > 100) return "traits_invalid";
        var reserved = false;
        foreach (var (key, item) in map)
        {
            if (!TraitKey.IsMatch(key) || !Scalar(item) || (item is string s && Points(s) > 256)) return "traits_invalid";
            if (secret && key == "email")
            {
                if (item is not null && (item is not string address || address.Length == 0)) return "traits_invalid";
                continue;
            }
            reserved |= key is "email" or "name" or "external_id";
        }
        return reserved ? "trait_reserved" : null;
    }

    private static string? Consent(object? value)
    {
        if (CrmJson.Entries(value) is not { Count: > 0 } map) return "consent_invalid";
        return map.All(e => e.Key is "analytics" or "marketing" && e.Value is "GRANTED" or "DENIED") ? null : "consent_invalid";
    }

    private static bool Short(object? value) => value is string s && Points(s) <= 64;

    private static string? Context(object? value)
    {
        if (CrmJson.Entries(value) is not { } map) return "context_invalid";
        foreach (var (key, item) in map)
        {
            if (key is "locale" or "timezone")
            {
                if (!Short(item)) return "context_invalid";
                continue;
            }
            if (!ContextFields.TryGetValue(key, out var fields) || CrmJson.Entries(item) is not { } inner) return "context_invalid";
            if (inner.Any(f => !fields.Contains(f.Key) || !Short(f.Value))) return "context_invalid";
            if (key == "library" && !(inner.Any(f => f.Key == "name" && f.Value is string { Length: > 0 })
                && inner.Any(f => f.Key == "version" && f.Value is string { Length: > 0 }))) return "context_invalid";
        }
        return CrmJson.Bytes(value) > 1024 ? "context_too_large" : null;
    }

    internal static bool ValidTimestamp(object? value) => value is string s && Timestamp.IsMatch(s)
        && DateTimeOffset.TryParseExact(s, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.F'Z'", "yyyy-MM-dd'T'HH:mm:ss.FF'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.FFF'Z'"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _);

    /// <summary>The first refusal in precedence order, or null. client selects the publishable route rules.</summary>
    internal static string? Validate(object? value, bool client, bool token)
    {
        if (CrmJson.Entries(value) is not { } entries) return "item_invalid";
        var item = new Dictionary<string, object?>();
        foreach (var (key, v) in entries) item[key] = v;
        if (item.GetValueOrDefault("type") is not string type || !Keys.TryGetValue(type, out var allowed)) return "item_invalid";
        if (item.Keys.Any(key => !allowed.Contains(key))) return "item_invalid";
        if (item.GetValueOrDefault("event_id") is not string id || !EventId.IsMatch(id)) return "invalid_event_id";
        if (!ValidTimestamp(item.GetValueOrDefault("timestamp"))) return "invalid_timestamp";
        var anonymous = item.TryGetValue("anonymous_id", out var anonymousId);
        var user = item.TryGetValue("user_id", out var userId);
        if (anonymous && !(anonymousId is string a && AnonymousId.IsMatch(a))) return "invalid_anonymous_id";
        if (user && !(userId is string u && UserId.IsMatch(u))) return "invalid_user_id";
        if (!anonymous && !user) return "identity_missing";
        var codes = type == "track"
            ? new[] { EventName(item.GetValueOrDefault("event")) ? null : "invalid_event_name",
                item.TryGetValue("properties", out var p) ? Properties(p) : null }
            : new[] { item.TryGetValue("traits", out var t) ? Traits(t, !client) : null,
                item.TryGetValue("consent", out var c) ? Consent(c) : null };
        var context = item.TryGetValue("context", out var x) ? Context(x) : null;
        if (codes.Append(context).FirstOrDefault(code => code is not null) is { } refusal) return refusal;
        if (client && (user || item.ContainsKey("traits")) && !token) return "identity_token_required";
        var consent = CrmJson.Entries(item.GetValueOrDefault("consent"));
        if (client && consent is not null && consent.Any(e => e.Key == "marketing" && Equals(e.Value, "GRANTED"))) return "consent_not_allowed";
        return null;
    }
}
