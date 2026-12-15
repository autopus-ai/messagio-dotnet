using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Msgmcp.Core;

namespace Msgmcp.Operations;

/// <summary>
/// Per-operation input checks and request encoding - the layer a contract generator may replace.
/// Every refusal happens before any request.
/// </summary>
internal static class Requests
{
    internal static readonly string[] States = ["accepted", "dispatching", "provider_accepted", "sent", "delivered", "failed", "delivery_unknown"];

    /// <summary>The reporting channel set, in contract order (contracts/v1/message-list.schema.json).</summary>
    internal static readonly string[] Channels = ["SMS", "LMS", "MMS", "ALIMTALK", "FRIENDTALK", "RCS", "NAVERTALK"];

    private static readonly Regex E164 = new(@"^\+[1-9][0-9]{7,14}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VariableName = new(@"^[A-Za-z][A-Za-z0-9_]{0,31}\z", RegexOptions.CultureInvariant);
    // The ledger cursor is the signed envelope "<payload>.<signature>", both base64url, at most 512 characters.
    internal static readonly Regex WalletCursor = new(@"^(?=.{1,512}\z)[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);

    internal static string Wire(MessageType type) => type.ToString().ToUpperInvariant();

    internal static string Wire(Mode mode) => mode.ToString().ToUpperInvariant();

    internal static string Wire(Classification value) => value.ToString().ToUpperInvariant();

    internal static bool IsE164(string? value) => value is not null && E164.IsMatch(value);

    internal static byte[] Composition(Composition c)
    {
        MsgmcpException.Require(c is not null);
        Params.Text(c!.SenderId, 128, true);
        MsgmcpException.Require(c.RequestedType is MessageType.Sms or MessageType.Lms or MessageType.Mms or MessageType.Auto);
        MsgmcpException.Require(IsE164(c.Recipient));
        Params.Text(c.Body, 2000, true);
        var variables = c.Variables ?? new Dictionary<string, string>();
        MsgmcpException.Require(variables.Count <= 16);
        foreach (var (name, value) in variables)
        {
            MsgmcpException.Require(VariableName.IsMatch(name));
            Params.Text(value, 512, false);
        }
        var map = new Dictionary<string, object> { ["sender_id"] = c.SenderId, ["recipient"] = c.Recipient };
        if (variables.Count > 0) map["variables"] = variables;
        map["classification"] = Wire(c.Classification);
        map["mode"] = Wire(c.Mode);
        map["requested_type"] = Wire(c.RequestedType);
        map["body"] = c.Body;
        if (c.Title is not null)
        {
            Params.Text(c.Title, 64, false);
            map["title"] = c.Title;
        }
        if (c.AssetId is not null)
        {
            Params.Visible(c.AssetId, 128);
            MsgmcpException.Require(c.RequestedType is MessageType.Mms or MessageType.Auto);
            map["media"] = new[] { new Dictionary<string, string> { ["asset_id"] = c.AssetId } };
        }
        else
        {
            MsgmcpException.Require(c.RequestedType != MessageType.Mms);
        }
        AdProjections.Write(c, map);
        var body = Params.Encode(map);
        MsgmcpException.Require(body.Length <= 16384);
        return body;
    }

    internal static byte[] Quote(QuoteInput input)
    {
        MsgmcpException.Require(input is not null && input.ProductCode is "message.sms" or "message.lms"
            && input.Quantity is >= 1 and <= 1000000);
        return Params.Encode(new Dictionary<string, object> { ["product_code"] = input!.ProductCode, ["quantity"] = input.Quantity });
    }

    internal static Dictionary<string, string> Page(int? limit, string? cursor, string cursorName, int cursorMax)
    {
        var values = new Dictionary<string, string>();
        if (limit is not null)
        {
            MsgmcpException.Require(limit is >= 1 and <= 100);
            values["limit"] = limit.Value.ToString(CultureInfo.InvariantCulture);
        }
        if (cursor is not null)
        {
            Params.Visible(cursor, cursorMax);
            values[cursorName] = cursor;
        }
        return values;
    }

    internal static Dictionary<string, string> WalletEntries(int? limit, string? cursor)
    {
        var values = Page(limit, null, "cursor", 512);
        if (cursor is not null)
        {
            MsgmcpException.Require(WalletCursor.IsMatch(cursor));
            values["cursor"] = cursor;
        }
        return values;
    }

    internal static void WalletSort(string? sort, string? order) =>
        MsgmcpException.Require((sort is null || sort == "created_at") && (order is null or "asc" or "desc"));

    internal static Dictionary<string, string> Filter(MessageFilter filter, string toName = "to")
    {
        MsgmcpException.Require(filter is not null && filter.From < filter.To && filter.To - filter.From <= TimeSpan.FromDays(31));
        var values = new Dictionary<string, string> { ["from"] = Params.Time(filter!.From), [toName] = Params.Time(filter.To) };
        if (filter.Status is not null)
        {
            MsgmcpException.Require(States.Contains(filter.Status));
            values["status"] = filter.Status;
        }
        if (filter.Type is { } type)
        {
            MsgmcpException.Require(Channels.Contains(Wire(type)));
            values["type"] = Wire(type);
        }
        return values;
    }

    internal static Dictionary<string, string> Metrics(MetricsWindow window)
    {
        MsgmcpException.Require(window is not null && window.Months is >= 1 and <= 12);
        var values = new Dictionary<string, string>
        {
            ["until"] = Params.Time(window!.Until),
            ["months"] = window.Months.ToString(CultureInfo.InvariantCulture),
        };
        if (window.Type is { } type)
        {
            MsgmcpException.Require(Channels.Contains(Wire(type)));
            values["type"] = Wire(type);
        }
        return values;
    }
}
