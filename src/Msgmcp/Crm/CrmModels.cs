using System;
using System.Collections.Generic;

namespace Msgmcp.Crm;

/// <summary>One event or identity item; a batch may mix both.</summary>
public abstract record CrmItem
{
    private protected CrmItem()
    {
    }

    public string? UserId { get; init; }

    public string? AnonymousId { get; init; }

    /// <summary>Minted as a lowercase UUIDv4 when null and returned, so the event can be resent as a replay.</summary>
    public string? EventId { get; init; }

    /// <summary>The current instant when null.</summary>
    public DateTimeOffset? Timestamp { get; init; }

    public IReadOnlyDictionary<string, object?>? Context { get; init; }
}

/// <summary>A named event; Properties hold JSON values (scalars, lists and string-keyed dictionaries).</summary>
public sealed record Track(string Event) : CrmItem
{
    public IReadOnlyDictionary<string, object?>? Properties { get; init; }
}

/// <summary>Attaches traits and consent to a user or an anonymous visitor.</summary>
public sealed record Identify : CrmItem
{
    public IReadOnlyDictionary<string, object?>? Traits { get; init; }

    public Consent? Consent { get; init; }
}

public enum ConsentValue { Granted, Denied }

/// <summary>A null member leaves that consent unchanged; at least one must be stated.</summary>
public sealed record Consent(ConsentValue? Analytics = null, ConsentValue? Marketing = null);

/// <summary>
/// A refused item. Index points into the caller's own list; Code is a contract rejection code, or
/// item_too_large for an item that could not fit in a request. dropped_consent is not a failure
/// and must not be retried.
/// </summary>
public sealed record Rejection(int Index, string Code);

public sealed record SingleResult(int Accepted, int Duplicate, IReadOnlyList<Rejection> Rejected, string EventId);

/// <summary>
/// A batch is cut into requests that commit independently. Unsent lists the caller indexes never
/// delivered because a request failed as a whole, and Error is that failure.
/// </summary>
public sealed record BatchResult(
    int Accepted, int Duplicate, IReadOnlyList<Rejection> Rejected, IReadOnlyList<string> EventIds,
    IReadOnlyList<int> Unsent, MsgmcpException? Error);
