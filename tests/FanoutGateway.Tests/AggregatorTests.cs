using FanoutGateway.Quotes;
using Microsoft.Extensions.Time.Testing;
using static FanoutGateway.Tests.TestSupport;

namespace FanoutGateway.Tests;

public class AggregatorTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly GatewayOptions _options = new()
    {
        Retry = new() { MaxRetries = 0 },
        Hedging = new() { Enabled = false },
        Breaker = new() { MinimumSamples = 1, WindowSize = 1 },
    };

    private ProviderGate Gate(IProviderClient client, int timeoutMs = 800) =>
        new(client, TimeSpan.FromMilliseconds(timeoutMs), _options, _time, Metrics());

    private Aggregator Aggregator(int budgetMs, params ProviderGate[] gates) =>
        new(gates, TimeSpan.FromMilliseconds(budgetMs), _time);

    [Theory]
    [InlineData(500, 1000, ProviderStatus.Timeout)]
    [InlineData(1000, 500, ProviderStatus.BudgetExceeded)]
    public async Task A_slow_provider_is_dropped_and_the_rest_returned(
        int timeoutMs, int budgetMs, ProviderStatus expected)
    {
        var aggregator = Aggregator(budgetMs,
            Gate(StubProvider.Returning("fast", Fare("ZX100", 100))),
            Gate(StubProvider.Hanging("slow"), timeoutMs));

        var pending = aggregator.FetchAsync(Query, CancellationToken.None);
        _time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.False(pending.IsCompleted);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        var result = await pending;

        Assert.True(result.IsPartial);
        Assert.False(result.IsFailed);
        Assert.Single(result.Offers);
        Assert.Equal(expected, result.Providers.Single(p => p.Name == "slow").Status);
    }

    [Fact]
    public async Task An_open_breaker_skips_the_provider_without_calling_it()
    {
        var broken = new StubProvider("broken", _ => Task.FromException<IReadOnlyList<Fare>>(new IOException()));
        var aggregator = Aggregator(1000, Gate(broken));

        var first = await aggregator.FetchAsync(Query, CancellationToken.None);
        var second = await aggregator.FetchAsync(Query, CancellationToken.None);

        Assert.Equal(ProviderStatus.Error, first.Providers[0].Status);
        Assert.Equal(ProviderStatus.BreakerOpen, second.Providers[0].Status);
        Assert.True(second.IsFailed);
        Assert.Equal(1, broken.Calls);
    }

    [Fact]
    public async Task A_caller_giving_up_is_not_held_against_the_provider()
    {
        var gate = Gate(StubProvider.Hanging("slow"));
        using var caller = new CancellationTokenSource();

        var pending = Aggregator(1000, gate).FetchAsync(Query, caller.Token);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(Resilience.BreakerState.Closed, gate.Breaker.State);
    }

    [Fact]
    public void The_same_flight_from_two_providers_becomes_one_offer_at_the_lower_price()
    {
        var offers = Quotes.Aggregator.Deduplicate(
        [
            ("b", Fare("ZX100", 120)),
            ("a", Fare("ZX100", 110)),
            ("a", Fare("QV200", 90)),
        ]);

        Assert.Equal(["QV200", "ZX100"], offers.Select(o => o.FlightNumber));
        Assert.Equal(("a", 110m), (offers[1].CheapestProvider, offers[1].Price));
        Assert.Equal(["a", "b"], offers[1].Providers);
    }
}
