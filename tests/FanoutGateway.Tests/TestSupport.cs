using System.Diagnostics.Metrics;
using FanoutGateway.Quotes;
using FanoutGateway.Telemetry;

namespace FanoutGateway.Tests;

internal static class TestSupport
{
    public static readonly QuoteQuery Query = new("LHR", "JFK", new DateOnly(2027, 3, 1));

    public static Fare Fare(string flight, decimal price) =>
        new(flight[..2], flight, new DateTime(2027, 3, 1, 9, 0, 0), "economy", price, "EUR");

    public static GatewayMetrics Metrics() => new(new TestMeterFactory());

    /// <summary>Lets queued continuations run. The limit only matters when a test is about to fail.</summary>
    public static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition was not reached");
            await Task.Delay(1);
        }
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options);
        public void Dispose() { }
    }
}

/// <summary>A provider whose behaviour is a delegate, so tests decide exactly when it answers.</summary>
internal sealed class StubProvider(string name, Func<CancellationToken, Task<IReadOnlyList<Fare>>> fetch)
    : IProviderClient
{
    private int _calls;

    public int Calls => _calls;
    public string Name => name;

    public Task<IReadOnlyList<Fare>> FetchAsync(QuoteQuery query, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return fetch(ct);
    }

    public static StubProvider Returning(string name, params Fare[] fares) =>
        new(name, _ => Task.FromResult<IReadOnlyList<Fare>>(fares));

    public static StubProvider Hanging(string name) => new(name, async ct =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return [];
    });
}
