using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Msgmcp.Core;
using Map = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Msgmcp.Operations;

/// <summary>
/// Projects answers, already decoded and shape-checked by the generated operations, into the
/// hand-written result types. A semantic drift - a total that does not add up, a quote that does
/// not match its request - is a protocol failure rather than a partially trusted value.
/// </summary>
internal static class Projections
{
    private static readonly Regex Id = new(@"^[!-~]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Mask = new(@"^\*{8}[0-9]{4}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Cursor = new(@"^[!-~]{1,256}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WalletCursor = Requests.WalletCursor;

    internal static void Check(bool ok)
    {
        if (!ok) throw MsgmcpException.ProtocolError();
    }

    internal static string Str(Map m, string key) => m.GetValueOrDefault(key) is string s ? s : throw MsgmcpException.ProtocolError();

    internal static long Count(Map m, string key) => m.GetValueOrDefault(key) is long n && n >= 0 ? n : throw MsgmcpException.ProtocolError();

    internal static Map Obj(object? value) => value as Map ?? throw MsgmcpException.ProtocolError();

    internal static List<object?> List(object? value) => value as List<object?> ?? throw MsgmcpException.ProtocolError();

    internal static MessageType Type(Map m)
    {
        var index = Array.IndexOf(Requests.Channels, Str(m, "resolved_type"));
        Check(index >= 0);
        return Enum.GetValues<MessageType>().First(t => Requests.Wire(t) == Requests.Channels[index]);
    }

    internal static Message Message(Map m)
    {
        Check(m.GetValueOrDefault("replayed") is null or bool);
        var id = Str(m, "message_id");
        var state = Str(m, "state");
        var mode = Str(m, "mode");
        var mask = Str(m, "recipient_mask");
        Check(Id.IsMatch(id) && Requests.States.Contains(state) && mode is "NORMAL" or "TEST" && Mask.IsMatch(mask));
        return new Message(id, state, m.GetValueOrDefault("replayed") is true, Type(m), mode == "TEST" ? Mode.Test : Mode.Normal,
            Count(m, "title_bytes"), Count(m, "body_bytes"), Count(m, "media_count"), mask);
    }

    internal static Preview Preview(Map m) =>
        new(Type(m), Str(m, "title"), Str(m, "body"), Count(m, "title_bytes"), Count(m, "body_bytes"),
            Count(m, "media_count"), Str(m, "composition_digest"), AdProjections.Warnings(m),
            AdProjections.Keywords(m), AdProjections.Advertising(m), AdProjections.Price(m));

    internal static MediaAsset Media(Map m)
    {
        var id = Str(m, "asset_id");
        var size = Count(m, "byte_count");
        Check(Id.IsMatch(id) && size is > 0 and <= 200000 && Str(m, "mime_type") == "image/jpeg");
        return new MediaAsset(id, "image/jpeg", size);
    }

    internal static Money Money(object? value, bool signed = false)
    {
        var m = Obj(value);
        Check(Equals(m.GetValueOrDefault("currency"), "KRW") && Equals(m.GetValueOrDefault("scale"), 2L)
            && m.GetValueOrDefault("amount_minor") is long amount && (signed || amount >= 0));
        return new Money("KRW", 2, (long)m["amount_minor"]!);
    }

    internal static WalletBalance Wallet(Map m)
    {
        var posted = Money(m.GetValueOrDefault("posted"));
        var held = Money(m.GetValueOrDefault("held"));
        var available = Money(m.GetValueOrDefault("available"));
        Check(posted.AmountMinor - held.AmountMinor == available.AmountMinor);
        return new WalletBalance(posted, held, available);
    }

    /// <summary>Binds a quote to its request: product, quantity, exact total and 201-fresh/200-replayed.</summary>
    internal static Quote Quote(int status, Map m, QuoteInput input)
    {
        Check(m.GetValueOrDefault("replayed") is bool);
        var replayed = (bool)m["replayed"]!;
        var id = Str(m, "quote_id");
        var unit = Money(m.GetValueOrDefault("unit"));
        var total = Money(m.GetValueOrDefault("total"));
        var quantity = Count(m, "quantity");
        long expected;
        try { expected = checked(unit.AmountMinor * quantity); }
        catch (OverflowException) { throw MsgmcpException.ProtocolError(); }
        Check(Id.IsMatch(id) && Str(m, "product_code") == input.ProductCode && quantity == input.Quantity && unit.AmountMinor > 0
            && expected == total.AmountMinor && ((status == 201 && !replayed) || (status == 200 && replayed)));
        return new Quote(id, input.ProductCode, quantity, unit, total, Str(m, "expires_at"), replayed);
    }

    internal static WalletEntriesPage WalletEntries(Map m, int? limit)
    {
        var rows = List(m.GetValueOrDefault("entries"));
        Check(rows.Count <= (limit ?? 50));
        var entries = rows.Select(value =>
        {
            var row = Obj(value);
            var id = Str(row, "entry_id");
            Check(id.Length > 0);
            return new WalletEntry(id, Money(row.GetValueOrDefault("delta"), true), Str(row, "created_at"));
        }).ToList();
        string? cursor = null;
        if (m.ContainsKey("next_cursor"))
        {
            cursor = Str(m, "next_cursor");
            Check(WalletCursor.IsMatch(cursor));
        }
        return new WalletEntriesPage(entries, cursor);
    }

    /// <summary>A cursor page of rows; message pages must name their last row as the next cursor.</summary>
    internal static Page Page(Map m, string rows, string cursorKey, int? limit)
    {
        var values = List(m.GetValueOrDefault(rows));
        Check(values.Count <= (limit ?? 100));
        var items = values.Select(Obj).ToList();
        var next = m.GetValueOrDefault(cursorKey);
        Check(next is null || (next is string text && Cursor.IsMatch(text)));
        foreach (var item in items)
        {
            if (rows == "messages")
            {
                var copy = item.Where(pair => pair.Key != "created_at").ToDictionary(pair => pair.Key, pair => pair.Value);
                copy["replayed"] = false;
                Message(copy);
                Str(item, "created_at");
            }
            else
            {
                Check(item.GetValueOrDefault(rows == "senders" ? "sender_id" : "suppression_id") is string id && Id.IsMatch(id));
            }
        }
        if (rows == "messages" && next is not null) Check(items.Count > 0 && Equals(next, items[^1].GetValueOrDefault("message_id")));
        return new Page(items, (string?)next);
    }

    /// <summary>Every declared state is counted and the counts add up to the stated total.</summary>
    internal static long Counts(Map m)
    {
        var counts = Obj(m.GetValueOrDefault("state_counts"));
        try
        {
            var sum = Requests.States.Aggregate(0L, (acc, state) => checked(acc + Count(counts, state)));
            Check(sum == Count(m, "total"));
            return sum;
        }
        catch (OverflowException) { throw MsgmcpException.ProtocolError(); }
    }

    internal static Map Summary(Map m, Dictionary<string, string> window)
    {
        Check(Equals(m.GetValueOrDefault("from"), window["from"]) && Equals(m.GetValueOrDefault("to"), window["to"]));
        Channels(m.GetValueOrDefault("channels"), Counts(m));
        return m;
    }

    internal static Map Metrics(Map m, int months)
    {
        var rows = List(m.GetValueOrDefault("months"));
        Check(m.GetValueOrDefault("from") is string && m.GetValueOrDefault("to") is string && rows.Count == months);
        long total = 0;
        var previous = "";
        foreach (var value in rows)
        {
            var month = Obj(value);
            var label = Str(month, "month");
            Check(string.CompareOrdinal(label, previous) > 0);
            previous = label;
            var sum = Counts(month);
            Channels(month.GetValueOrDefault("channels"), sum);
            total += sum;
        }
        Check(total == Count(m, "total"));
        return m;
    }

    private static void Channels(object? value, long total)
    {
        long sum = 0;
        foreach (var slice in Obj(value).Values) sum += Counts(Obj(slice));
        Check(sum == total);
    }

    internal static Map Pricing(Map m)
    {
        var rates = List(m.GetValueOrDefault("rates"));
        Check(m.GetValueOrDefault("as_of") is string && rates.Count is >= 2 and <= 3);
        var seen = new HashSet<string>();
        foreach (var value in rates)
        {
            var rate = Obj(value);
            var code = Str(rate, "product_code");
            Check(code is "message.sms" or "message.lms" or "message.mms" && seen.Add(code)
                && rate.GetValueOrDefault("scope") is "GLOBAL" or "WORKSPACE" && Money(rate.GetValueOrDefault("unit")).AmountMinor > 0);
        }
        Check(seen.Contains("message.sms") && seen.Contains("message.lms"));
        return m;
    }
}
