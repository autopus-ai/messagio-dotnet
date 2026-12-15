using System;

namespace Msgmcp;

/// <summary>
/// The closed failure kinds. BodySearchNotEnabled is its own kind, as in the TypeScript SDK: the
/// query was well formed and the workspace simply has not opted in to message body search.
/// </summary>
public enum ErrorKind
{
    Validation,
    Http,
    Network,
    Aborted,
    Protocol,
    BodySearchNotEnabled,
}

/// <summary>
/// A sanitized failure. It never carries upstream text, URLs, request data, the API key or the
/// original transport exception: only a closed kind, the HTTP status, a bounded refusal code from
/// the route's own vocabulary and the server's request id when it stated one. A network failure
/// after a mutation may have an unknown outcome: reconcile with the same idempotency key.
/// </summary>
public class MsgmcpException : Exception
{
    public MsgmcpException(ErrorKind kind, int? status = null, string? code = null, string? requestId = null, string? reason = null,
        int? retryAfter = null, string? envelope = null)
        : base("msgmcp " + Name(kind) + " error")
    {
        Kind = kind;
        Status = status;
        Code = code ?? Name(kind);
        RequestId = requestId;
        Reason = reason;
        RetryAfter = retryAfter;
        Envelope = envelope;
    }

    public ErrorKind Kind { get; }

    public int? Status { get; }

    /// <summary>The declared refusal code; "http_error" for an unrecognised one, the kind's name otherwise.</summary>
    public string Code { get; }

    public string? RequestId { get; }

    /// <summary>Present on send_auth_required and foreign_access_denied: the gate's bounded reason.</summary>
    public string? Reason { get; }

    /// <summary>Seconds from a Retry-After answer header.</summary>
    public int? RetryAfter { get; }

    /// <summary>Generated operations: the refusal envelope read ("p1", "p2" or "error_string").</summary>
    public string? Envelope { get; }

    /// <summary>
    /// The Idempotency-Key the failed request carried (the caller's or, on an operation whose key is
    /// optional, the one generated for the call); null when it carried none. Call again with it to
    /// reconcile an ambiguous outcome. The idempotency key deduplicates acceptance of a request; it
    /// does not make delivery exactly-once.
    /// </summary>
    public string? IdempotencyKey { get; internal set; }

    /// <summary>How many attempts the call started, on a failure of a generated operation; otherwise null.</summary>
    public int? Attempts { get; internal set; }

    /// <summary>A P1 guidance of retryable false, the one guidance value the client obeys.</summary>
    internal bool RefusesRetry { get; set; }

    internal static string Name(ErrorKind kind) => kind switch
    {
        ErrorKind.Validation => "validation",
        ErrorKind.Http => "http",
        ErrorKind.Network => "network",
        ErrorKind.Aborted => "aborted",
        ErrorKind.Protocol => "protocol",
        _ => "body_search_not_enabled",
    };

    internal static MsgmcpException Validation(string? code = null) => new(ErrorKind.Validation, null, code);

    /// <summary>
    /// A malformed or refused answer; code names the rule when one applies: redirect, response_too_large,
    /// duplicate_key, depth_exceeded, token_limit, invalid_json, invalid_shape.
    /// </summary>
    internal static MsgmcpException ProtocolError(string? code = null, int? status = null) => new(ErrorKind.Protocol, status, code);

    internal static void Require(bool valid)
    {
        if (!valid) throw Validation();
    }
}

/// <summary>
/// A send held for a workspace administrator's approval (전송자격인증 사후승인). Nothing was sent; it
/// goes out after an OWNER or ADMIN approves it in the console. Kind Http, status 202, code
/// post_approval_pending, so a caller can never mistake waiting for acceptance.
/// </summary>
public sealed class PostApprovalPendingException : MsgmcpException
{
    internal PostApprovalPendingException(string approvalId, string expiresAt, bool replayed)
        : base(ErrorKind.Http, 202, "post_approval_pending")
    {
        ApprovalId = approvalId;
        ExpiresAt = expiresAt;
        Replayed = replayed;
    }

    public string ApprovalId { get; }

    public string ExpiresAt { get; }

    public bool Replayed { get; }
}

/// <summary>
/// The step-up gate requires 발신번호 추가인증 before this send. Reason names why (new_sender,
/// expired, ip_changed, device_changed, bulk, invalid_sender, ...). Nothing was sent.
/// </summary>
public sealed class SendAuthRequiredException : MsgmcpException
{
    internal SendAuthRequiredException(int status, string? requestId, string reason, string? senderId, bool bulk)
        : base(ErrorKind.Http, status, "send_auth_required", requestId, reason)
    {
        SenderId = senderId;
        Bulk = bulk;
    }

    public string? SenderId { get; }

    public bool Bulk { get; }
}
