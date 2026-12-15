using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using Map = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Msgmcp.Core;

/// <summary>
/// Reads a generated operation's refusal into the typed error. The envelopes are P2
/// {"error":{"code","message","request_id",...}}, P1 {"code","message"} (optionally field, reason,
/// index, request_id and the email guidance; no other member) and the gate's {"error":"code","reason",...}. A code surfaces only when it is declared (the contract's
/// x-msgmcp-error-codes plus the gate and route codes of ErrorMapper); anything else is
/// "http_error". The request id comes from the body, else from X-Request-Id; Retry-After is
/// reported in seconds. Messages are never kept.
/// </summary>
internal static class Refusal
{
    private static readonly Regex VisibleId = new("^[!-~]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex CodeToken = new("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex ReasonToken = new("^[a-z_]{1,32}$", RegexOptions.CultureInvariant);
    private static readonly Regex Seconds = new("^[0-9]{1,9}$", RegexOptions.CultureInvariant);

    internal static MsgmcpException From(int status, IReadOnlyDictionary<string, string> headers, object? value, IReadOnlySet<string> codes)
    {
        var header = Visible(headers.GetValueOrDefault("x-request-id"));
        var retry = headers.GetValueOrDefault("retry-after") is { } text && Seconds.IsMatch(text)
            ? int.Parse(text, CultureInfo.InvariantCulture) : (int?)null;
        if (value is not Map body) return new MsgmcpException(ErrorKind.Http, status, "http_error", header, null, retry);
        switch (body.GetValueOrDefault("error"))
        {
            case string code:
                return new MsgmcpException(ErrorKind.Http, status, Known(code, codes), header, Reason(body.GetValueOrDefault("reason")), retry, "error_string");
            case Map error:
                var request = Visible(error.GetValueOrDefault("request_id")) ?? header;
                var known = Known(error.GetValueOrDefault("code"), codes);
                var reason = Reason(error.GetValueOrDefault("reason"));
                if (known == "send_auth_required" && reason is not null)
                    return new SendAuthRequiredException(status, request, reason, Visible(error.GetValueOrDefault("sender_id")),
                        Equals(error.GetValueOrDefault("bulk"), true));
                var kind = known == "body_search_not_enabled" ? ErrorKind.BodySearchNotEnabled : ErrorKind.Http;
                return new MsgmcpException(kind, status, known, request, reason, retry, "p2");
        }
        if (Flat(body))
            return new MsgmcpException(ErrorKind.Http, status, Known(body["code"], codes),
                header ?? Visible(body.GetValueOrDefault("request_id")), null, retry, "p1");
        return new MsgmcpException(ErrorKind.Http, status, "http_error", header, null, retry);
    }

    /// <summary>
    /// The flat P1 body: code and a non-empty message, optionally field, reason, index (>= 0) and
    /// request_id (the email error body), and the email guidance: impact,
    /// next_action and actor (strings), retryable (a boolean) and retry_after_seconds (>= 0); their
    /// values are not kept. Any other or wrong-typed member is not P1.
    /// </summary>
    private static bool Flat(Map body) =>
        body.GetValueOrDefault("code") is string && body.GetValueOrDefault("message") is string { Length: > 0 }
        && body.All(member => member.Key switch
        {
            "code" or "message" or "field" or "reason" or "request_id" or "impact" or "next_action" or "actor" => member.Value is string,
            "retryable" => member.Value is bool,
            "index" or "retry_after_seconds" => Count(member.Value),
            _ => false,
        });

    private static bool Count(object? value) =>
        value is long count && count >= 0 || value is double real && real >= 0 && real == System.Math.Floor(real);

    private static string Known(object? code, IReadOnlySet<string> codes) =>
        code is string text && CodeToken.IsMatch(text)
            && (codes.Contains(text) || ErrorMapper.Route.Contains(text) || ErrorMapper.Gate.Contains(text) || text == "foreign_access_denied")
            ? text : "http_error";

    private static string? Visible(object? value) => value is string text && VisibleId.IsMatch(text) ? text : null;

    private static string? Reason(object? value) => value is string text && ReasonToken.IsMatch(text) ? text : null;
}
