using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Msgmcp.Core;

namespace Msgmcp.Crm;

/// <summary>
/// Writes CRM track and identify events from a customer backend with a secret ingest key
/// (msk_ev_&lt;id&gt;.&lt;secret&gt;), per contracts/v1/crm-ingest.schema.json. The routes are
/// write-only. Items are checked locally in the contract's precedence order, and a batch is cut
/// into requests within the 500-item and 512 KB caps. Retries are off by default; ingest
/// deduplicates on event_id, so a caller may opt in to up to ten retries of 429, 5xx and network
/// failures, each resending the identical item.
/// </summary>
public sealed class CrmIngestClient : IDisposable
{
    private const int SingleMaxBytes = 32_768, BatchMaxItems = 500, BatchMaxBytes = 524_288, CallMaxItems = 10_000;
    private static readonly int Envelope = Encoding.UTF8.GetByteCount("{\"batch\":[],\"sent_at\":\"0000-00-00T00:00:00.000Z\"}");
    private static readonly Regex SecretKey = new(@"^msk_ev_[0-9a-f]{32}\.[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant);
    private readonly CrmTransport transport;
    private readonly Func<DateTimeOffset> clock;

    public CrmIngestClient(string origin, string secretKey, int maxRetries = 0, MsgmcpClientOptions? options = null)
        : this(origin, secretKey, maxRetries, options, null, null, null)
    {
    }

    internal CrmIngestClient(string origin, string secretKey, int maxRetries, MsgmcpClientOptions? options,
        Func<long, CancellationToken, Task>? sleeper, Func<double>? random, Func<DateTimeOffset>? clock)
    {
        options ??= new MsgmcpClientOptions();
        MsgmcpException.Require(secretKey is not null && SecretKey.IsMatch(secretKey));
        MsgmcpException.Require(maxRetries is >= 0 and <= 10);
        var http = new Transport(secretKey!, options.Timeout, options.ConnectTimeout);
        transport = new CrmTransport(Transport.Origin(origin), http, maxRetries,
            sleeper ?? ((ms, cancel) => Task.Delay(TimeSpan.FromMilliseconds(ms), cancel)), random ?? Random.Shared.NextDouble);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public Task<SingleResult> TrackAsync(Track item, CancellationToken cancellationToken = default) =>
        SingleAsync("/v1/track", item, cancellationToken);

    public Task<SingleResult> IdentifyAsync(Identify item, CancellationToken cancellationToken = default) =>
        SingleAsync("/v1/identify", item, cancellationToken);

    /// <summary>
    /// Sends every valid item in order. A request that fails as a whole stops delivery: the
    /// remaining caller indexes are returned as Unsent with that failure. Resending the same items
    /// with the returned event ids is safe.
    /// </summary>
    public async Task<BatchResult> BatchAsync(IReadOnlyList<CrmItem> items, CancellationToken cancellationToken = default)
    {
        MsgmcpException.Require(items is not null && items.Count is > 0 and <= CallMaxItems && items.All(i => i is not null));
        var prepared = items!.Select(Map).ToList();
        var rejected = new List<Rejection>();
        var valid = new List<int>();
        var sizes = new List<int>();
        for (var index = 0; index < prepared.Count; index++)
        {
            if (Refusal(prepared[index]) is { } code) rejected.Add(new Rejection(index, code));
            else
            {
                valid.Add(index);
                sizes.Add(CrmJson.Bytes(prepared[index]));
            }
        }
        var split = CrmRules.Split(sizes, BatchMaxItems, BatchMaxBytes, Envelope);
        rejected.AddRange(split.Oversize.Select(position => new Rejection(valid[position], "item_too_large")));
        int accepted = 0, duplicate = 0;
        var unsent = new List<int>();
        MsgmcpException? error = null;
        foreach (var positions in split.Chunks)
        {
            var chunk = positions.Select(p => valid[p]).ToList();
            if (error is not null)
            {
                unsent.AddRange(chunk);
                continue;
            }
            var batch = chunk.Select(i => (object?)prepared[i]).ToList();
            try
            {
                var answer = await transport.PostAsync("/v1/batch", () => Encoding.UTF8.GetBytes(CrmJson.Write(
                    new Dictionary<string, object?> { ["batch"] = batch, ["sent_at"] = Now() })), chunk.Count, cancellationToken).ConfigureAwait(false);
                accepted += answer.Accepted;
                duplicate += answer.Duplicate;
                rejected.AddRange(answer.Rejected.Select(row => new Rejection(chunk[row.Index], row.Code)));
            }
            catch (MsgmcpException failure)
            {
                error = failure;
                unsent.AddRange(chunk);
            }
        }
        rejected.Sort((left, right) => left.Index.CompareTo(right.Index));
        return new BatchResult(accepted, duplicate, rejected, prepared.Select(i => (string)i["event_id"]!).ToList(), unsent, error);
    }

    public void Dispose() => transport.Dispose();

    private async Task<SingleResult> SingleAsync(string path, CrmItem input, CancellationToken cancel)
    {
        MsgmcpException.Require(input is not null);
        var item = Map(input!);
        if (Refusal(item) is { } code) throw new MsgmcpException(ErrorKind.Validation, null, code);
        byte[] Body() => Encoding.UTF8.GetBytes(CrmJson.Write(new Dictionary<string, object?>(item) { ["sent_at"] = Now() }));
        if (Body().Length > SingleMaxBytes) throw new MsgmcpException(ErrorKind.Validation, null, "item_too_large");
        var answer = await transport.PostAsync(path, Body, 1, cancel).ConfigureAwait(false);
        return new SingleResult(answer.Accepted, answer.Duplicate, answer.Rejected, (string)item["event_id"]!);
    }

    private string? Refusal(Dictionary<string, object?> item)
    {
        if (CrmValidation.Validate(item, false, false) is { } code) return code;
        var now = Now();
        return CrmRules.AdjustClock(now, now, (string)item["timestamp"]!).Outcome == "too_old" ? "too_old" : null;
    }

    // The wire item in the contract's member order, minting event_id and timestamp when absent. A
    // caller's malformed event id is kept so validation refuses it rather than replacing it.
    private Dictionary<string, object?> Map(CrmItem input)
    {
        var item = new Dictionary<string, object?>
        {
            ["type"] = input is Track ? "track" : "identify",
            ["event_id"] = input.EventId ?? Guid.NewGuid().ToString("D"),
        };
        if (input is Track track) item["event"] = track.Event;
        if (input.AnonymousId is not null) item["anonymous_id"] = input.AnonymousId;
        if (input.UserId is not null) item["user_id"] = input.UserId;
        item["timestamp"] = input.Timestamp is { } at ? CrmRules.Format(at) : Now();
        if (input is Track { Properties: { } properties }) item["properties"] = properties;
        if (input is Identify identify)
        {
            if (identify.Traits is not null) item["traits"] = identify.Traits;
            if (identify.Consent is { } consent)
            {
                var map = new Dictionary<string, object?>();
                if (consent.Analytics is { } analytics) map["analytics"] = analytics == ConsentValue.Granted ? "GRANTED" : "DENIED";
                if (consent.Marketing is { } marketing) map["marketing"] = marketing == ConsentValue.Granted ? "GRANTED" : "DENIED";
                item["consent"] = map;
            }
        }
        if (input.Context is not null) item["context"] = input.Context;
        return item;
    }

    private string Now() => CrmRules.Format(clock());
}
