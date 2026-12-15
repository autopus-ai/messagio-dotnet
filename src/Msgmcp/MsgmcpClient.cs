using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Msgmcp.Core;
using Msgmcp.Generated;
using Msgmcp.Generated.Models;
using Msgmcp.Operations;
using Map = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace Msgmcp;

/// <summary>
/// The original API-key client, kept for its friendlier inputs and projections. Every method
/// validates its input, then delegates to the generated operation of the same name (see
/// <see cref="Api"/>) and projects the answer. Message and media routes go to the P5 origin;
/// senders, suppressions, wallet and pricing to the public origin. It retries only the calls the
/// contract marks safe (<see cref="MsgmcpClientOptions.MaxRetries"/>) and never follows a redirect: after an ambiguous mutation failure, reconcile with the same persisted
/// idempotency key - a new key can duplicate the effect. Cancelling the token aborts the
/// pending request (kind Aborted).
/// </summary>
public sealed class MsgmcpClient : IDisposable
{
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private readonly Runtime runtime;

    public MsgmcpClient(string publicOrigin, string p5Origin, string apiKey, MsgmcpClientOptions? options = null)
    {
        MsgmcpException.Require(apiKey is not null);
        runtime = new Runtime(publicOrigin, p5Origin, null, apiKey, null, null, null, options);
        Api = new MsgmcpApi(runtime);
    }

    /// <summary>The generated operations (every family of the contract) on the same runtime.</summary>
    public MsgmcpApi Api { get; }

    /// <summary>POST /v1/messages. The caller persists and reuses idempotencyKey for reconciliation.</summary>
    public async Task<Message> SendAsync(Composition input, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        Params.Visible(idempotencyKey, 128);
        var answer = await Api.Messages.SendAsync(Body(input), idempotencyKey, cancellationToken).ConfigureAwait(false);
        return AdProjections.Accepted(Json(answer));
    }

    public async Task<Preview> PreviewAsync(Composition input, CancellationToken cancellationToken = default) =>
        Projections.Preview((await Api.Messages.PreviewAsync(Body(input), cancellationToken).ConfigureAwait(false)).ToJson());

    public async Task<Message> GetMessageAsync(string messageId, CancellationToken cancellationToken = default)
    {
        Params.Segment(messageId);
        return Projections.Message((await Api.Messages.GetMessageAsync(messageId, cancellationToken).ConfigureAwait(false)).ToJson());
    }

    public async Task<Page> ListMessagesAsync(PageQuery? query = null, CancellationToken cancellationToken = default)
    {
        Requests.Page(query?.Limit, query?.Cursor, "after_id", 128);
        var page = await Api.Messages.ListMessagesAsync(query?.Cursor, query?.Limit, cancellationToken).ConfigureAwait(false);
        return Projections.Page(page.ToJson(), "messages", "next_after_id", query?.Limit);
    }

    public async Task<Page> SearchMessagesAsync(MessageFilter filter, PageQuery? query = null, CancellationToken cancellationToken = default)
    {
        var values = Requests.Filter(filter);
        Requests.Page(query?.Limit, query?.Cursor, "after_id", 128);
        var page = await Api.Messages.SearchMessagesAsync(values["from"], values["to"], afterId: query?.Cursor, limit: query?.Limit,
            status: Status(values), type: Type(values), cancellationToken: cancellationToken).ConfigureAwait(false);
        return Projections.Page(page.ToJson(), "messages", "next_after_id", query?.Limit);
    }

    public async Task<Map> SummarizeMessagesAsync(MessageFilter filter, CancellationToken cancellationToken = default)
    {
        var values = Requests.Filter(filter);
        var summary = await Api.Messages.SummarizeMessagesAsync(values["from"], values["to"], status: Status(values), type: Type(values),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return Projections.Summary(summary.ToJson(), values);
    }

    /// <summary>
    /// GET /v1/messages/metrics: monthly totals for 1-12 Korean calendar months ending with the
    /// month of the window's until instant.
    /// </summary>
    public async Task<Map> GetMessageMetricsAsync(MetricsWindow window, CancellationToken cancellationToken = default)
    {
        var values = Requests.Metrics(window);
        var answer = await Api.Messages.MessageMetricsAsync(values["until"], window.Months, Type(values), cancellationToken)
            .ConfigureAwait(false);
        return Projections.Metrics(answer.ToJson(), window.Months);
    }

    public async Task<Download> ExportMessagesAsync(MessageFilter filter, CancellationToken cancellationToken = default)
    {
        var values = Requests.Filter(filter);
        var bytes = await Api.Messages.ExportMessagesAsync(values["from"], values["to"], status: Status(values), type: Type(values),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return Workbook(bytes, "message-results.xlsx");
    }

    /// <summary>POST /v1/media: one JPEG of at most 200,000 bytes, sent as multipart/form-data.</summary>
    public async Task<MediaAsset> CreateMediaAsync(byte[] jpeg, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        Params.Visible(idempotencyKey, 128);
        MsgmcpException.Require(jpeg is not null && jpeg.Length is > 0 and <= 200000);
        var answer = await Api.Messages.CreateMediaAsync([new Part("media", "image/jpeg", (byte[])jpeg!.Clone())], idempotencyKey,
            cancellationToken).ConfigureAwait(false);
        return Projections.Media(answer.ToJson());
    }

    public async Task<MediaAsset> GetMediaAsync(string assetId, CancellationToken cancellationToken = default)
    {
        Params.Segment(assetId);
        return Projections.Media((await Api.Messages.GetMediaAsync(assetId, cancellationToken).ConfigureAwait(false)).ToJson());
    }

    public async Task<Page> ListSendersAsync(PageQuery? query = null, CancellationToken cancellationToken = default)
    {
        Requests.Page(query?.Limit, query?.Cursor, "cursor", 256);
        var page = await Api.Senders.ListSendersAsync(query?.Cursor, query?.Limit, cancellationToken).ConfigureAwait(false);
        return Projections.Page(page.ToJson(), "senders", "next_cursor", query?.Limit);
    }

    public async Task<Page> ListSuppressionsAsync(SuppressionQuery? query = null, CancellationToken cancellationToken = default)
    {
        Requests.Page(query?.Limit, query?.Cursor, "cursor", 256);
        if (query?.SenderId is { } sender) Params.Visible(sender, 128);
        var answer = await Api.Suppressions.ListSuppressionsAsync(query?.Cursor, query?.Limit, query?.SenderId, cancellationToken).ConfigureAwait(false);
        var page = Projections.Page(answer.ToJson(), "suppressions", "next_cursor", query?.Limit ?? 50);
        foreach (var row in page.Items) Projections.Check(query?.SenderId is null || Equals(row.GetValueOrDefault("sender_id"), query.SenderId));
        return page;
    }

    public async Task<WalletBalance> GetWalletBalanceAsync(CancellationToken cancellationToken = default) =>
        Projections.Wallet((await Api.Billing.GetWalletBalanceAsync(cancellationToken).ConfigureAwait(false)).ToJson());

    public Task<WalletEntriesPage> ListWalletEntriesAsync(WalletEntriesQuery? query = null, CancellationToken cancellationToken = default) =>
        ListWalletEntriesAsync(query, null, null, cancellationToken);

    /// <summary>One ledger page sorted by <paramref name="sort"/> ("created_at" or null) in <paramref name="order"/>
    /// ("asc", "desc" or null for newest first). A cursor only continues the sort and order it was made for.</summary>
    public async Task<WalletEntriesPage> ListWalletEntriesAsync(WalletEntriesQuery? query, string? sort, string? order,
        CancellationToken cancellationToken = default)
    {
        Requests.WalletEntries(query?.Limit, query?.Cursor);
        Requests.WalletSort(sort, order);
        var page = await Api.Billing.ListWalletEntriesAsync(query?.Cursor, query?.Limit, order, sort, cancellationToken).ConfigureAwait(false);
        return Projections.WalletEntries(page.ToJson(), query?.Limit);
    }

    public async Task<Download> ExportWalletEntriesAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken = default)
    {
        var values = Requests.Filter(new MessageFilter(from, until), "until");
        var bytes = await Api.Billing.ExportWalletEntriesAsync(values["from"], values["until"], cancellationToken).ConfigureAwait(false);
        return Workbook(bytes, "wallet-ledger.xlsx");
    }

    public async Task<Map> GetCurrentPricingAsync(CancellationToken cancellationToken = default) =>
        Projections.Pricing((await Api.Billing.GetCurrentPricingAsync(cancellationToken).ConfigureAwait(false)).ToJson());

    /// <summary>POST /v1/pricing/quotes: 201 is a fresh quote, 200 a replay of the same idempotency key.</summary>
    public async Task<Quote> CreateQuoteAsync(QuoteInput input, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        Params.Visible(idempotencyKey, 128);
        var body = BillingPublicQuoteRequest.FromJson(StrictJson.ParseBounded(StrictJson.Decode(Requests.Quote(input)), 8, 64));
        var answer = await Api.Billing.CreateQuoteAsync(body, idempotencyKey, cancellationToken).ConfigureAwait(false);
        return Projections.Quote(answer.Replayed ? 200 : 201, answer.ToJson(), input);
    }

    public override string ToString() => "MsgmcpClient[credentials=redacted]";

    public void Dispose() => runtime.Dispose();

    private static MessageComposition Body(Composition input) =>
        MessageComposition.FromJson(StrictJson.ParseBounded(StrictJson.Decode(Requests.Composition(input)), 8, 256));

    // Json reads a generated answer (a model, or one member of a union) as the map the projections read.
    private static Map Json(object? answer) => answer is IWireModel model ? model.ToJson() : Projections.Obj(answer);

    private static MessageSearchStatus? Status(Dictionary<string, string> values) =>
        values.TryGetValue("status", out var status) ? MessageSearchStatusWire.Parse(status) : null;

    private static MessageSearchMessageType? Type(Dictionary<string, string> values) =>
        values.TryGetValue("type", out var type) ? MessageSearchMessageTypeWire.Parse(type) : null;

    private static Download Workbook(byte[] bytes, string filename)
    {
        Projections.Check(bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 3 && bytes[3] == 4);
        return new Download(bytes, filename, Xlsx);
    }
}
