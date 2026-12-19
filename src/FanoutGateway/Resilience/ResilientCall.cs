namespace FanoutGateway.Resilience;

public enum AttemptKind { Primary, Retry, Hedge }

/// <summary>A failure worth trying again: the same request might well succeed a moment later.</summary>
public sealed class TransientException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// One logical call made of up to several physical attempts: a primary, an optional hedge if the
/// primary is slow, and retries if attempts fail. The first success wins and the rest are cancelled.
/// </summary>
public sealed class ResilientCall(
    RetryOptions retry, HedgeOptions hedging, ExtraLoadBudget budget, TimeProvider time)
{
    public async Task<T> ExecuteAsync<T>(
        Func<AttemptKind, CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        using var losers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.OnPrimaryCall();

        var inFlight = new List<Task<T>> { attempt(AttemptKind.Primary, losers.Token) };
        var retriesLeft = retry.MaxRetries;
        var hedgeTimer = hedging.Enabled
            ? Task.Delay(TimeSpan.FromMilliseconds(hedging.DelayMs), time, losers.Token)
            : null;

        try
        {
            while (true)
            {
                IEnumerable<Task> waitFor = hedgeTimer is null ? inFlight : [.. inFlight, hedgeTimer];
                var finished = await Task.WhenAny(waitFor);
                ct.ThrowIfCancellationRequested();

                if (finished == hedgeTimer)
                {
                    hedgeTimer = null;
                    if (budget.TrySpend())
                        inFlight.Add(attempt(AttemptKind.Hedge, losers.Token));
                    continue;
                }

                var done = (Task<T>)finished;
                inFlight.Remove(done);
                if (done.IsCompletedSuccessfully)
                    return done.Result;

                // Another attempt is still running; it may yet succeed.
                if (inFlight.Count > 0)
                {
                    _ = done.Exception;
                    continue;
                }

                if (done.Exception?.InnerException is TransientException && retriesLeft > 0 && budget.TrySpend())
                {
                    retriesLeft--;
                    hedgeTimer = null; // one kind of extra attempt at a time
                    var jittered = retry.BackoffMs * (0.5 + Random.Shared.NextDouble());
                    await Task.Delay(TimeSpan.FromMilliseconds(jittered), time, ct);
                    inFlight.Add(attempt(AttemptKind.Retry, losers.Token));
                    continue;
                }

                return await done; // rethrows the failure
            }
        }
        finally
        {
            await losers.CancelAsync();
            foreach (var abandoned in inFlight)
                _ = abandoned.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
