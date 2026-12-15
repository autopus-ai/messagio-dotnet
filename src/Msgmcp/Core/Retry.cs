using System;
using System.Threading;
using System.Threading.Tasks;

namespace Msgmcp.Core;

/// <summary>The monotonic time, sleep, randomness and attempt deadline the retry rule runs on.</summary>
internal interface IRetryClock
{
    TimeSpan Now();

    Task DelayAsync(TimeSpan wait, CancellationToken cancel);

    double Random();

    /// <summary>A token source that ends with the caller's token or after the attempt's timeout.</summary>
    CancellationTokenSource Deadline(TimeSpan timeout, CancellationToken cancel);
}

internal sealed class SystemRetryClock : IRetryClock
{
    private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();

    public TimeSpan Now() => System.Diagnostics.Stopwatch.GetElapsedTime(started);

    public Task DelayAsync(TimeSpan wait, CancellationToken cancel) => Task.Delay(wait, cancel);

    public double Random() => System.Random.Shared.NextDouble();

    public CancellationTokenSource Deadline(TimeSpan timeout, CancellationToken cancel)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        source.CancelAfter(timeout);
        return source;
    }
}

/// <summary>
/// The retry rule of generated operations. The contract's x-msgmcp-retry on the
/// descriptor decides whether a call may repeat at all; nothing here looks at the method or the
/// key. Only 429, 5xx and network failures repeat, the key and the body bytes stay the ones the
/// first attempt sent, and MaxRetries 0 is one attempt. Cancelling during a wait ends the call at
/// once (kind Aborted).
/// </summary>
internal static class RetryPolicy
{
    private const int DefaultMaxRetries = 2;
    private static readonly TimeSpan DefaultTotal = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxTotal = TimeSpan.FromSeconds(90);
    // A longer Retry-After is not waited out: the failure returns at once, with RetryAfter.
    private static readonly TimeSpan MaxRetryAfterWait = TimeSpan.FromSeconds(30);
    private const double BackoffBaseMs = 500;
    private const double BackoffCapMs = 8000;

    /// <summary>Runs attempt until it answers or a failure is final, which then reports the attempts.</summary>
    internal static async Task<object?> DriveAsync(OperationSpec op, int? maxRetries, TimeSpan? totalTimeout, TimeSpan timeout,
        IRetryClock clock, Func<TimeSpan, Task<object?>> attempt, CancellationToken cancel)
    {
        var wanted = maxRetries ?? DefaultMaxRetries;
        var total = totalTimeout ?? DefaultTotal;
        MsgmcpException.Require(wanted is >= 0 and <= 5 && total > TimeSpan.Zero && total <= MaxTotal);
        var retries = op.Retry is "safe" or "keyed" ? wanted : 0;
        var deadline = clock.Now() + total;
        MsgmcpException? last = null;
        for (var attempts = 1; ; attempts++)
        {
            MsgmcpException failure;
            var left = deadline - clock.Now();
            var limit = retries == 0 || timeout <= left ? timeout : left;
            // A deadline already passed starts no attempt: CancelAfter refuses a negative span.
            if (limit <= TimeSpan.Zero) throw last ?? new MsgmcpException(ErrorKind.Network) { Attempts = attempts - 1 };
            try
            {
                return await attempt(limit).ConfigureAwait(false);
            }
            catch (MsgmcpException error)
            {
                failure = error;
            }
            last = failure;
            failure.Attempts = attempts;
            if (attempts > retries || !Retryable(failure)) throw failure;
            var wait = Wait(failure, attempts, clock);
            if (wait > MaxRetryAfterWait || wait >= deadline - clock.Now()) throw failure;
            try
            {
                await clock.DelayAsync(wait, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new MsgmcpException(ErrorKind.Aborted) { Attempts = attempts };
            }
            if (deadline - clock.Now() <= TimeSpan.Zero) throw failure;
        }
    }

    private static TimeSpan Wait(MsgmcpException failure, int attempts, IRetryClock clock)
    {
        var baseMs = Math.Min(BackoffCapMs, BackoffBaseMs * Math.Pow(2, attempts - 1));
        var backoff = TimeSpan.FromMilliseconds(baseMs / 2 + clock.Random() * (baseMs / 2));
        var stated = TimeSpan.FromSeconds(failure.RetryAfter ?? 0);
        return stated > backoff ? stated : backoff;
    }

    private static bool Retryable(MsgmcpException failure) => failure.Kind switch
    {
        ErrorKind.Network => true,
        ErrorKind.Http => (failure.Status == 429 || failure.Status >= 500) && !failure.RefusesRetry,
        _ => false,
    };
}
