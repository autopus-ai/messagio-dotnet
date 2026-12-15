using System;
using System.Collections.Generic;

namespace Msgmcp;

public enum Classification { Transactional, Advertisement }

public enum Mode { Normal, Test }

/// <summary>Compositions use Sms, Lms, Mms or Auto; reporting axes also accept every stored channel.</summary>
public enum MessageType { Sms, Lms, Mms, Auto, Alimtalk, Friendtalk, Rcs, Navertalk }

/// <summary>One single-recipient message; Variables maps names to values. ToString is redacted.</summary>
public sealed record Composition(
    string SenderId,
    string Recipient,
    Classification Classification,
    Mode Mode,
    MessageType RequestedType,
    string Body,
    string? Title = null,
    IReadOnlyDictionary<string, string>? Variables = null,
    string? AssetId = null,
    AdOptions? Advertising = null)
{
    public override string ToString() => "Composition[redacted]";
}

public sealed record PageQuery(int? Limit = null, string? Cursor = null);

/// <summary>A window of at most 31 days, optionally narrowed by state and channel.</summary>
public sealed record MessageFilter(DateTimeOffset From, DateTimeOffset To, string? Status = null, MessageType? Type = null);

/// <summary>A closed monthly window ending at Until: 1-12 months.</summary>
public sealed record MetricsWindow(DateTimeOffset Until, int Months = 1, MessageType? Type = null);

public sealed record SuppressionQuery(string? SenderId = null, int? Limit = null, string? Cursor = null);

/// <summary>message.sms or message.lms, quantity 1-1,000,000.</summary>
public sealed record QuoteInput(string ProductCode, long Quantity);

public sealed record WalletEntriesQuery(int? Limit = null, string? Cursor = null);

/// <summary>
/// A masked message projection. delivery_unknown is a state, never a retry signal. A send answer
/// may be "scheduled" by the advertising night deferral (Deferred set) and carries its advertising
/// findings, composition and price; reads leave them empty.
/// </summary>
public sealed record Message(
    string MessageId, string State, bool Replayed, MessageType ResolvedType, Mode Mode,
    long TitleBytes, long BodyBytes, long MediaCount, string RecipientMask,
    Deferral? Deferred = null, IReadOnlyList<ComplianceWarning>? ComplianceWarnings = null,
    AdvertisingComposition? Advertising = null, MessagePrice? Price = null);

/// <summary>An advisory or enforced advertising finding of a preview.</summary>
public sealed record ComplianceWarning(string Code, string Severity);

public sealed record Preview(
    MessageType ResolvedType, string Title, string Body, long TitleBytes, long BodyBytes, long MediaCount,
    string CompositionDigest, IReadOnlyList<ComplianceWarning> ComplianceWarnings,
    IReadOnlyList<string>? AdKeywords = null, AdvertisingComposition? Advertising = null, MessagePrice? Price = null)
{
    public override string ToString() => "Preview[redacted]";
}

public sealed record MediaAsset(string AssetId, string MimeType, long ByteCount);

/// <summary>KRW at scale 2: AmountMinor is hundredths of a won.</summary>
public sealed record Money(string Currency, int Scale, long AmountMinor);

/// <summary>Posted - Held = Available. Separate reads are not an atomic snapshot.</summary>
public sealed record WalletBalance(Money Posted, Money Held, Money Available);

/// <summary>A priced quote. Creating it does not debit the wallet.</summary>
public sealed record Quote(string QuoteId, string ProductCode, long Quantity, Money Unit, Money Total, string ExpiresAt, bool Replayed);

/// <summary>One signed ledger entry.</summary>
public sealed record WalletEntry(string EntryId, Money Delta, string CreatedAt);

public sealed record WalletEntriesPage(IReadOnlyList<WalletEntry> Entries, string? NextCursor);

/// <summary>Rows as decoded JSON objects; request the next page explicitly with NextCursor.</summary>
public sealed record Page(IReadOnlyList<IReadOnlyDictionary<string, object?>> Items, string? NextCursor);

/// <summary>An XLSX export as received.</summary>
public sealed record Download(byte[] Bytes, string Filename, string ContentType)
{
    public override string ToString() => "Download[filename=" + Filename + "]";
}
