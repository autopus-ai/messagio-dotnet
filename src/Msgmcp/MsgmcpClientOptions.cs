using System;

namespace Msgmcp;

/// <summary>Timeouts and retries for one client. The defaults are 10 s to connect and 30 s per attempt.</summary>
public sealed record MsgmcpClientOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(Generated.Defaults.TimeoutSeconds);

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many times a call the contract marks safe may be retried: 0-5, default 2. 0 is one attempt
    /// and also turns the total deadline off. A value out of range refuses the call before sending.
    /// </summary>
    public int? MaxRetries { get; init; }

    /// <summary>The deadline of a retried call from its first attempt: at most 90 s, default 60 s.</summary>
    public TimeSpan? TotalTimeout { get; init; }

    internal Core.IRetryClock? Clock { get; init; }
}
