
namespace Msgmcp;

/// <summary>
/// Advertising request fields, valid only with Classification.Advertisement; null keeps the
/// server default. Compose: "auto" (default) or "manual". SenderName: 1-20 characters, at most 60
/// UTF-8 bytes. NightPolicy: "defer" (default), "refuse" or "allow" inside 20:50-08:01 KST.
/// </summary>
public sealed record AdOptions(string? Compose = null, string? SenderName = null, string? NightPolicy = null);

/// <summary>An advertising send reserved for the next 08:01 KST: Status is SCHEDULED; instants are RFC 3339.</summary>
public sealed record Deferral(string Status, string ScheduledAt, string DeferredFrom);

/// <summary>
/// What the server did to an ADVERTISEMENT message. RenderedPrefix and RenderedSuffix are the exact
/// text put before and after the member's body; AddedBytes may be negative.
/// </summary>
public sealed record AdvertisingComposition(
    bool Applied, string? Compose, string? SenderName, string? OptOutNumber, string TitleLabelFix, string? LabelFix,
    bool SenderInserted, bool FooterAppended, string RenderedPrefix, string RenderedSuffix, long AddedBytes,
    string? TypeBefore, string? TypeAfter);

/// <summary>KRW minor units (scale 2); UnitMinor and CostMinor are null while no rate is published.</summary>
public sealed record MessagePrice(string ResolvedType, long? UnitMinor, long? CostMinor, PriceBefore? Before);

/// <summary>The type and unit price before the advertising text changed the type.</summary>
public sealed record PriceBefore(string ResolvedType, long? UnitMinor);
