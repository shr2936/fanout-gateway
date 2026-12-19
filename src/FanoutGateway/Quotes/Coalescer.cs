using System.Collections.Concurrent;

namespace FanoutGateway.Quotes;

/// <summary>Concurrent requests for the same key share one in-flight piece of work ("single flight").</summary>
public sealed class Coalescer<T>
{
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> _inFlight = new();

    /// <param name="work">
    /// Deliberately takes no caller token: the result is shared, so one caller disconnecting must not
    /// cancel it for the others. The work has to bound its own duration.
    /// </param>
    /// <returns>The value, and whether this caller joined work that someone else started.</returns>
    public async Task<(T Value, bool Joined)> RunAsync(string key, Func<Task<T>> work, CancellationToken ct)
    {
        Lazy<Task<T>>? mine = null;
        mine = new Lazy<Task<T>>(async () =>
        {
            try
            {
                // Yield first so that the removal below can never run before the entry has been added.
                await Task.Yield();
                return await work();
            }
            finally
            {
                _inFlight.TryRemove(KeyValuePair.Create(key, mine!));
            }
        });

        var shared = _inFlight.GetOrAdd(key, mine);
        return (await shared.Value.WaitAsync(ct), !ReferenceEquals(shared, mine));
    }
}
