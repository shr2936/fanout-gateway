using FanoutGateway.Resilience;
using Microsoft.Extensions.Time.Testing;

namespace FanoutGateway.Tests;

public class CircuitBreakerTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly CircuitBreaker _breaker;

    public CircuitBreakerTests() => _breaker = new CircuitBreaker(
        new BreakerOptions { WindowSize = 10, MinimumSamples = 4, FailureRatio = 0.5, OpenMs = 1000 }, _time);

    private void Call(bool success)
    {
        Assert.True(_breaker.TryEnter(out var ticket));
        _breaker.Record(ticket, success);
    }

    private void Trip()
    {
        for (var i = 0; i < 4; i++) Call(success: false);
        Assert.Equal(BreakerState.Open, _breaker.State);
    }

    [Fact]
    public void Stays_closed_below_the_minimum_sample_count()
    {
        for (var i = 0; i < 3; i++) Call(success: false);
        Assert.Equal(BreakerState.Closed, _breaker.State);
    }

    [Fact]
    public void Old_outcomes_leave_the_window()
    {
        for (var i = 0; i < 10; i++) Call(success: true);
        for (var i = 0; i < 4; i++) Call(success: false);
        Assert.Equal(BreakerState.Closed, _breaker.State);

        Call(success: false); // five failures in the last ten
        Assert.Equal(BreakerState.Open, _breaker.State);
    }

    [Fact]
    public void Open_breaker_rejects_until_the_cool_off_then_admits_one_probe()
    {
        Trip();
        _time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(_breaker.TryEnter(out _));

        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(_breaker.TryEnter(out var probe));
        Assert.True(probe.IsProbe);
        Assert.False(_breaker.TryEnter(out _));
    }

    [Theory]
    [InlineData(true, BreakerState.Closed)]
    [InlineData(false, BreakerState.Open)]
    public void Probe_outcome_decides_the_next_state(bool success, BreakerState expected)
    {
        Trip();
        _time.Advance(TimeSpan.FromSeconds(1));
        Call(success);
        Assert.Equal(expected, _breaker.State);
    }

    [Fact]
    public void Late_results_from_before_the_trip_are_ignored()
    {
        Assert.True(_breaker.TryEnter(out var slow));
        Trip();
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(_breaker.TryEnter(out _));

        _breaker.Record(slow, success: true);
        Assert.Equal(BreakerState.HalfOpen, _breaker.State);
    }

    [Fact]
    public void Abandoned_probe_frees_the_slot()
    {
        Trip();
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(_breaker.TryEnter(out var probe));

        _breaker.Abandon(probe);
        Assert.True(_breaker.TryEnter(out _));
    }
}
