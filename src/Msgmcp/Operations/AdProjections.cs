using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Msgmcp.Core;
using Map = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Msgmcp.Operations;

/// <summary>The advertising members of the preview and send answers, and the advertising request fields.</summary>
internal static class AdProjections
{
    /// <summary>The contract's compliance_warning enum in answer order.</summary>
    internal static readonly string[] WarningCodes =
    [
        "ad_prefix_missing", "ad_optout_missing", "ad_sender_missing", "ad_night_window",
        "ad_label_changed_type", "ad_night_deferred", "looks_like_advertisement",
    ];

    private static readonly string[] LabelFixes = ["exact", "leading_space_removed", "lookalike_replaced", "inserted"];
    private static readonly string[] SendTypes = ["SMS", "LMS", "MMS"];
    private static readonly Regex OptOut = new(@"^080[0-9]{5,10}\z", RegexOptions.CultureInvariant);

    private static void Check(bool ok) => Projections.Check(ok);

    /// <summary>Writes the advertising request fields; any of them on a TRANSACTIONAL send is refused locally.</summary>
    internal static void Write(Composition c, Dictionary<string, object> map)
    {
        var ad = c.Advertising;
        if (ad is null || (ad.Compose is null && ad.SenderName is null && ad.NightPolicy is null)) return;
        MsgmcpException.Require(c.Classification == Classification.Advertisement);
        if (ad.Compose is not null)
        {
            MsgmcpException.Require(ad.Compose is "auto" or "manual");
            map["ad_compose"] = ad.Compose;
        }
        if (ad.SenderName is not null)
        {
            Params.Text(ad.SenderName, 60, true);
            MsgmcpException.Require(Runes(ad.SenderName) <= 20);
            map["ad_sender_name"] = ad.SenderName;
        }
        if (ad.NightPolicy is not null)
        {
            MsgmcpException.Require(ad.NightPolicy is "defer" or "refuse" or "allow");
            map["night_policy"] = ad.NightPolicy;
        }
    }

    /// <summary>A send answer: the read projection plus the scheduled state and the advertising members.</summary>
    internal static Message Accepted(Map m)
    {
        var state = Projections.Str(m, "state");
        Map read = state == "scheduled" ? m.ToDictionary(p => p.Key, p => p.Key == "state" ? "accepted" : p.Value) : m;
        var message = Projections.Message(read) with { State = state };
        var deferred = Deferral(m);
        Check(deferred is null || state == "scheduled");
        return message with
        {
            Deferred = deferred, ComplianceWarnings = Warnings(m), Advertising = Advertising(m), Price = Price(m),
        };
    }

    internal static IReadOnlyList<ComplianceWarning> Warnings(Map m)
    {
        var warnings = new List<ComplianceWarning>();
        if (!m.ContainsKey("compliance_warnings")) return warnings;
        var rows = Projections.List(m["compliance_warnings"]);
        Check(rows.Count >= 1 && rows.Count <= WarningCodes.Length);
        foreach (var value in rows)
        {
            var row = Projections.Obj(value);
            var code = Projections.Str(row, "code");
            var severity = Projections.Str(row, "severity");
            Check(WarningCodes.Contains(code) && warnings.All(w => w.Code != code) && severity is "ADVISORY" or "ENFORCED");
            warnings.Add(new ComplianceWarning(code, severity));
        }
        return warnings;
    }

    internal static IReadOnlyList<string>? Keywords(Map m)
    {
        if (!m.ContainsKey("ad_keywords")) return null;
        var rows = Projections.List(m["ad_keywords"]);
        Check(rows.Count is >= 1 and <= 32);
        return rows.Select(value => value is string word && word.Length > 0 && Runes(word) <= 32
            ? word : throw MsgmcpException.ProtocolError()).ToList();
    }

    internal static AdvertisingComposition? Advertising(Map m)
    {
        if (!m.ContainsKey("advertising")) return null;
        var a = Projections.Obj(m["advertising"]);
        var compose = Optional(a, "compose");
        var name = Optional(a, "sender_name");
        var number = Optional(a, "opt_out_number");
        var titleFix = Projections.Str(a, "title_label_fix");
        var labelFix = Optional(a, "label_fix");
        Check((compose is null or "auto" or "manual") && (labelFix is null || LabelFixes.Contains(labelFix))
            && (titleFix == "" || LabelFixes.Contains(titleFix)) && (name is null || (name.Length > 0 && Runes(name) <= 20))
            && (number is null || OptOut.IsMatch(number)));
        return new AdvertisingComposition(Flag(a, "applied"), compose, name, number, titleFix, labelFix,
            Flag(a, "sender_inserted"), Flag(a, "footer_appended"), Projections.Str(a, "rendered_prefix"),
            Projections.Str(a, "rendered_suffix"), a.GetValueOrDefault("added_bytes") is long added ? added : throw MsgmcpException.ProtocolError(),
            SendType(a, "type_before", true), SendType(a, "type_after", true));
    }

    internal static MessagePrice? Price(Map m)
    {
        if (!m.ContainsKey("price")) return null;
        var p = Projections.Obj(m["price"]);
        PriceBefore? before = null;
        if (p.ContainsKey("before"))
        {
            var b = Projections.Obj(p["before"]);
            before = new PriceBefore(SendType(b, "resolved_type", false)!, OptionalCount(b, "unit_minor"));
        }
        return new MessagePrice(SendType(p, "resolved_type", false)!, OptionalCount(p, "unit_minor"), OptionalCount(p, "cost_minor"), before);
    }

    /// <summary>The night deferral members come together or not at all.</summary>
    internal static Deferral? Deferral(Map m)
    {
        if (!m.ContainsKey("status") && !m.ContainsKey("scheduled_at") && !m.ContainsKey("deferred_from")) return null;
        var status = Projections.Str(m, "status");
        var at = Projections.Str(m, "scheduled_at");
        var from = Projections.Str(m, "deferred_from");
        Check(status == "SCHEDULED" && Instant(at) && Instant(from));
        return new Deferral(status, at, from);
    }

    private static bool Instant(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _) && value.Contains('T');

    private static string? Optional(Map m, string key) => m.ContainsKey(key) ? Projections.Str(m, key) : null;

    private static long? OptionalCount(Map m, string key) => m.ContainsKey(key) ? Projections.Count(m, key) : null;

    private static bool Flag(Map m, string key) => m.GetValueOrDefault(key) is bool b ? b : throw MsgmcpException.ProtocolError();

    private static string? SendType(Map m, string key, bool optional)
    {
        if (optional && !m.ContainsKey(key)) return null;
        var value = Projections.Str(m, key);
        Check(SendTypes.Contains(value));
        return value;
    }

    private static int Runes(string value) => value.EnumerateRunes().Count();
}
