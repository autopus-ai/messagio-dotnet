using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Msgmcp.Core;
using Map = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Msgmcp.Crm;

internal sealed record CrmAnswer(int Accepted, int Duplicate, List<Rejection> Rejected);

/// <summary>
/// One ingest POST with the contract's opt-in retry rule. Only a code from the contract's errors
/// table is surfaced; the message is dropped because it may echo request content. A rejection
/// index outside the request it answers is a protocol failure.
/// </summary>
internal sealed class CrmTransport : IDisposable
{
    // Internal for CrmContractTests, which holds both sets to the contract.
    internal static readonly HashSet<string> Errors = new(("validation_failed invalid_json invalid_event_name invalid_event_id "
        + "invalid_anonymous_id invalid_user_id invalid_timestamp identity_missing properties_invalid properties_too_large "
        + "traits_invalid trait_reserved consent_invalid context_invalid context_too_large item_invalid too_old "
        + "attribute_unregistered attribute_limit_reached event_name_blocked event_name_limit_reached event_name_unregistered "
        + "unauthorized identity_token_invalid forbidden origin_not_allowed app_id_not_allowed identity_token_required "
        + "consent_not_allowed consent_wording_required not_found method_not_allowed event_id_conflict crm_identity_conflict profile_erasing phone_unlink_denied_consent "
        + "payload_too_large batch_too_large unsupported_media_type rate_limited crm_quota_exceeded profile_cap_reached "
        + "internal_error crm_unavailable").Split(' '));
    internal static readonly HashSet<string> Rejections = new(("item_invalid invalid_event_id invalid_timestamp invalid_anonymous_id "
        + "invalid_user_id identity_missing invalid_event_name properties_invalid properties_too_large traits_invalid trait_reserved "
        + "consent_invalid context_invalid context_too_large identity_token_required consent_not_allowed consent_wording_required too_old event_id_conflict "
        + "dropped_consent attribute_unregistered attribute_limit_reached event_name_blocked event_name_limit_reached "
        + "event_name_unregistered crm_identity_conflict profile_erasing profile_cap_reached phone_unlink_denied_consent").Split(' '));
    private static readonly Regex RetryAfter = new(@"^[0-9]{1,6}\z", RegexOptions.CultureInvariant);
    private const long MaxDelay = 60_000;

    private readonly string origin;
    private readonly Transport http;
    private readonly int maxRetries;
    private readonly Func<long, CancellationToken, Task> sleeper;
    private readonly Func<double> random;

    internal CrmTransport(string origin, Transport http, int maxRetries, Func<long, CancellationToken, Task> sleeper, Func<double> random)
    {
        this.origin = origin;
        this.http = http;
        this.maxRetries = maxRetries;
        this.sleeper = sleeper;
        this.random = random;
    }

    /// <summary>The contract's schedule: min(60 s, 1 s * 2^attempt), equal jitter, at least Retry-After.</summary>
    internal static long Backoff(int attempt, double random, long retryAfter)
    {
        var delay = Math.Min(MaxDelay, 1000L << Math.Min(attempt, 16));
        var jittered = (long)(delay / 2.0 + random * delay / 2.0);
        return Math.Min(MaxDelay, Math.Max(jittered, retryAfter));
    }

    internal async Task<CrmAnswer> PostAsync(string path, Func<byte[]> body, int items, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (status, answer, retryAfter) = await SendAsync(path, body(), cancel).ConfigureAwait(false);
            if (status == 200) return Result(answer, items);
            var code = Code(answer);
            // A 429 profile_cap_reached is a rejection, not back-pressure: a retry is refused again.
            var retryable = status == 0 || (status == 429 && code != "profile_cap_reached") || status >= 500;
            if (!retryable || attempt >= maxRetries)
                throw status == 0 ? new MsgmcpException(ErrorKind.Network) : new MsgmcpException(ErrorKind.Http, status, code ?? "http_error");
            await sleeper(Backoff(attempt, random(), retryAfter), cancel).ConfigureAwait(false);
        }
    }

    private async Task<(int, Map?, long)> SendAsync(string path, byte[] body, CancellationToken cancel)
    {
        Answer response;
        try
        {
            response = await http.RequestAsync(origin + path, HttpMethod.Post, body, null, "application/json", Transport.JsonLimit, cancel).ConfigureAwait(false);
        }
        catch (MsgmcpException failure) when (failure.Kind == ErrorKind.Network)
        {
            return (0, null, 0);
        }
        var header = response.Header("retry-after") ?? "";
        var retryAfter = RetryAfter.IsMatch(header) ? long.Parse(header, CultureInfo.InvariantCulture) * 1000 : 0;
        try
        {
            if (response.Header("content-type") != "application/json") throw MsgmcpException.ProtocolError();
            var text = StrictJson.Decode(response.Body);
            http.RejectCredential(text);
            return (response.Status, StrictJson.Parse(text) as Map ?? throw MsgmcpException.ProtocolError(), retryAfter);
        }
        catch (MsgmcpException) when (response.Status == 429 || response.Status >= 500)
        {
            // An intermediary's 429 or 5xx often carries an HTML page; it is still retryable.
            return (response.Status, null, retryAfter);
        }
    }

    private static string? Code(Map? body)
    {
        if (body is null || body.Count != 1 || body.GetValueOrDefault("error") is not Map inner || inner.Count != 2
            || inner.GetValueOrDefault("message") is not string || inner.GetValueOrDefault("code") is not string code) return null;
        return Errors.Contains(code) ? code : null;
    }

    private static int Count(object? value, int max) =>
        value is long n && n >= 0 && n <= max ? (int)n : throw MsgmcpException.ProtocolError();

    internal static CrmAnswer Result(Map? body, int items)
    {
        if (body is null || body.Count != 3 || body.GetValueOrDefault("rejected") is not List<object?> rows || rows.Count > items)
            throw MsgmcpException.ProtocolError();
        var accepted = Count(body.GetValueOrDefault("accepted"), items);
        var duplicate = Count(body.GetValueOrDefault("duplicate"), items);
        var rejected = new List<Rejection>();
        foreach (var value in rows)
        {
            if (value is not Map row || row.Count != 2 || row.GetValueOrDefault("code") is not string code || !Rejections.Contains(code))
                throw MsgmcpException.ProtocolError();
            rejected.Add(new Rejection(Count(row.GetValueOrDefault("index"), items - 1), code));
        }
        if (accepted + duplicate + rejected.Count > items) throw MsgmcpException.ProtocolError();
        return new CrmAnswer(accepted, duplicate, rejected);
    }

    public void Dispose() => http.Dispose();
}
