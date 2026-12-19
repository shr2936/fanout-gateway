using FanoutGateway.Resilience;
using Microsoft.Extensions.Time.Testing;

namespace FanoutGateway.Tests;

public class ResilientCallTests
{
    private readonly FakeTimeProvider _time = new();

    /// <summary>Each attempt is a promise the test resolves by hand.</summary>
    private sealed class Attempts
    {
        public List<(AttemptKind Kind, TaskCompletionSource<string> Result, CancellationToken Token)> All { get; } = [];

        public Task<string> Start(AttemptKind kind, CancellationToken ct)
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (All) All.Add((kind, result, ct));
            return result.Task;
        }
    }

    private ResilientCall Call(bool hedge, int retries = 0, ExtraLoadBudget? budget = null) => new(
        new RetryOptions { MaxRetries = retries, BackoffMs = 0 },
        new HedgeOptions { Enabled = hedge, DelayMs = 100 },
        budget ?? new ExtraLoadBudget(1),
        _time);

    [Fact]
    public async Task Slow_primary_is_hedged_and_the_loser_cancelled()
    {
        var attempts = new Attempts();
        var call = Call(hedge: true).ExecuteAsync(attempts.Start, CancellationToken.None);

        _time.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Single(attempts.All);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        await TestSupport.Until(() => attempts.All.Count == 2);

        Assert.Equal(AttemptKind.Hedge, attempts.All[1].Kind);
        attempts.All[1].Result.SetResult("hedge");
        Assert.Equal("hedge", await call);
        Assert.True(attempts.All[0].Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Fast_answer_needs_no_hedge()
    {
        var attempts = new Attempts();
        var call = Call(hedge: true).ExecuteAsync(attempts.Start, CancellationToken.None);
        attempts.All[0].Result.SetResult("primary");

        Assert.Equal("primary", await call);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(attempts.All);
    }

    [Fact]
    public async Task A_failed_hedge_does_not_fail_the_call()
    {
        var attempts = new Attempts();
        var call = Call(hedge: true).ExecuteAsync(attempts.Start, CancellationToken.None);
        _time.Advance(TimeSpan.FromMilliseconds(100));
        await TestSupport.Until(() => attempts.All.Count == 2);

        attempts.All[1].Result.SetException(new TransientException("boom"));
        attempts.All[0].Result.SetResult("primary");

        Assert.Equal("primary", await call);
    }

    [Fact]
    public async Task Transient_failures_are_retried_only_up_to_the_limit()
    {
        var count = 0;
        var call = Call(hedge: false, retries: 2).ExecuteAsync<string>(
            (_, _) => Task.FromException<string>(new TransientException($"failure {++count}")), CancellationToken.None);

        var error = await Assert.ThrowsAsync<TransientException>(() => call);
        Assert.Equal("failure 3", error.Message);
    }

    [Fact]
    public async Task Other_failures_are_not_retried()
    {
        var count = 0;
        var call = Call(hedge: false, retries: 2).ExecuteAsync<string>(
            (_, _) =>
            {
                count++;
                return Task.FromException<string>(new InvalidOperationException("bad request"));
            },
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Extra_load_budget_limits_retries_across_calls()
    {
        var budget = new ExtraLoadBudget(ratio: 0);
        var resilient = Call(hedge: false, retries: 1, budget);
        var attempts = 0;

        for (var i = 0; i < 50; i++)
        {
            await Assert.ThrowsAsync<TransientException>(() => resilient.ExecuteAsync<string>(
                (_, _) =>
                {
                    attempts++;
                    return Task.FromException<string>(new TransientException("down"));
                },
                CancellationToken.None));
        }

        Assert.Equal(50 + (int)ExtraLoadBudget.Capacity, attempts);
    }
}
