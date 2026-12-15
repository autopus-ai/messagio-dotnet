using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Msgmcp.Core;

/// <summary>
/// The gate and route refusal vocabularies (mirroring packages/sdk/src/errors.ts) and the typed
/// 202 hold. Refusal reads the envelopes; these sets extend the contract's declared codes.
/// </summary>
internal static class ErrorMapper
{
    internal static readonly HashSet<string> Gate = new(
        ("send_auth_required mfa_required step_up_required identity_verification_required credential_binding_mismatch "
        + "unbound_credential_blocked connector_approval_pending connector_send_blocked post_approval_conflict "
        + "post_approval_rate_limited send_body_unreadable send_body_too_large send_sender_required send_body_noncanonical "
        + "step_up_unavailable").Split(' '));

    internal static readonly HashSet<string> Route = new(
        ("message_export_limit body_search_not_enabled validation_failed invalid_utf8 body_required sms_body_too_large "
        + "message_body_too_large title_too_large type_content_mismatch variable_invalid variable_missing variable_unused "
        + "media_invalid unsupported_scope unauthorized authentication_busy insufficient_scope not_found method_not_allowed "
        + "idempotency_conflict sender_version_conflict suppression_version_conflict suppression_release_forbidden "
        + "sender_not_approved sender_review_not_approved sender_blocked recipient_suppressed product_not_found rate_not_found "
        + "money_overflow quote_expired insufficient_funds not_ready media_contract_unavailable policy_unavailable billing_busy "
        + "internal_error rate_limited compliance_overloaded content_blocked content_held content_hold_failed").Split(' '));

    private static readonly Regex VisibleId = new("^[!-~]{1,128}$", RegexOptions.CultureInvariant);

    /// <summary>Throws the held-send error when a 202 answer is a hold rather than an acceptance.</summary>
    internal static void RaiseIfHeld(int status, IReadOnlyDictionary<string, object?> body)
    {
        if (status != 202 || !Equals(body.GetValueOrDefault("status"), "post_approval_pending")) return;
        if (body.GetValueOrDefault("approval_id") is not string id || !VisibleId.IsMatch(id)
            || body.GetValueOrDefault("expires_at") is not string expires || expires.Length is 0 or > 64)
            throw MsgmcpException.ProtocolError();
        throw new PostApprovalPendingException(id, expires, Equals(body.GetValueOrDefault("replayed"), true));
    }
}
