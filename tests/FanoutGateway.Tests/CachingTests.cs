using FanoutGateway.Quotes;
using Microsoft.Extensions.Time.Testing;
using static FanoutGateway.Tests.TestSupport;

namespace FanoutGateway.Tests;

public class CoalescerTests
{
    [Fact]
    public async Task Concurrent_callers_share_one_execution()
    {
        var coalescer = new Coalescer<string>();
        var release = new TaskCompletionSource<string>();
        var runs = 0;
        Task<string> Work()
        {
            Interlocked.Increment(ref runs);
            return release.Task;
        }

        var callers = Enumerable.Range(0, 20)
            .Select(_ => coalescer.RunAsync("key", Work, CancellationToken.None)).ToList();
        release.SetResult("value");
        var results = await Task.WhenAll(callers);

        Assert.Equal(1, runs);
        Assert.All(results, r => Assert.Equal("value", r.Value));
        Assert.Equal(19, results.Count(r => r.Joined));
    }

    [Fact]
    public async Task One_caller_cancelling_leaves_the_others_waiting_for_the_result()
    {
        var coalescer = new Coalescer<string>();
        var release = new TaskCompletionSource<string>();
        using var impatient = new CancellationTokenSource();

        var first = coalescer.RunAsync("key", () => release.Task, impatient.Token);
        var second = coalescer.RunAsync("key", () => release.Task, CancellationToken.None);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        release.SetResult("value");
        Assert.Equal("value", (await second).Value);
    }

    [Fact]
    public async Task A_failure_is_not_remembered()
    {
        var coalescer = new Coalescer<string>();

        await Assert.ThrowsAsync<IOException>(() => coalescer.RunAsync(
            "key", () => Task.FromException<string>(new IOException()), CancellationToken.None));
        var (value, joined) = await coalescer.RunAsync("key", () => Task.FromResult("ok"), CancellationToken.None);

        Assert.Equal("ok", value);
        Assert.False(joined);
    }
}

public class TtlCacheTests
{
    [Fact]
    public void Entries_expire_and_size_stays_bounded()
    {
        var time = new FakeTimeProvider();
        var cache = new TtlCache<string>(maxEntries: 10, time);
        cache.Set("a", "1", TimeSpan.FromSeconds(1));
        Assert.Equal("1", cache.Get("a"));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.Get("a"));

        for (var i = 0; i < 100; i++)
            cache.Set($"k{i}", "v", TimeSpan.FromSeconds(60 + i));
        Assert.InRange(cache.Count, 1, 10);
        Assert.Equal("v", cache.Get("k99"));
    }
}

public class QuoteServiceTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly GatewayOptions _options = new()
    {
        Retry = new() { MaxRetries = 0 },
        Hedging = new() { Enabled = false },
        Cache = new() { TtlMs = 10_000, PartialTtlMs = 1000, SnapshotTtlMs = 60_000 },
    };

    private QuoteService Service(params IProviderClient[] clients)
    {
        var metrics = Metrics();
        var gates = clients
            .Select(c => new ProviderGate(c, TimeSpan.FromSeconds(1), _options, _time, metrics)).ToList();
        return new QuoteService(new Aggregator(gates, TimeSpan.FromSeconds(1), _time), _options, _time, metrics);
    }

    [Theory]
    [InlineData(false, 9_000)]
    [InlineData(true, 999)]
    public async Task Partial_results_are_cached_for_less_time(bool oneFails, int stillCachedAfterMs)
    {
        var good = StubProvider.Returning("good", Fare("ZX100", 100));
        var other = oneFails
            ? new StubProvider("other", _ => Task.FromException<IReadOnlyList<Fare>>(new IOException()))
            : StubProvider.Returning("other");
        var service = Service(good, other);

        await service.SearchAsync(Query, 10, CancellationToken.None);
        _time.Advance(TimeSpan.FromMilliseconds(stillCachedAfterMs));
        Assert.Equal(CacheOutcome.Hit, (await service.SearchAsync(Query, 10, CancellationToken.None)).Cache);

        _time.Advance(TimeSpan.FromMilliseconds(1000));
        Assert.Equal(CacheOutcome.Miss, (await service.SearchAsync(Query, 10, CancellationToken.None)).Cache);
    }

    [Fact]
    public async Task Cursor_pages_come_from_the_original_result_set_even_after_prices_change()
    {
        var price = 100m;
        var provider = new StubProvider("p", _ => Task.FromResult<IReadOnlyList<Fare>>(
            [.. Enumerable.Range(0, 5).Select(i => Fare($"ZX10{i}", price + i))]));
        var service = Service(provider);

        var first = await service.SearchAsync(Query, 2, CancellationToken.None);
        price = 500m;
        _time.Advance(TimeSpan.FromSeconds(30)); // past the cache TTL, inside the snapshot TTL
        await service.SearchAsync(Query, 2, CancellationToken.None);
        var second = service.NextPage(first.NextCursor!, 2)!;
        var third = service.NextPage(second.NextCursor!, 2)!;

        Assert.Equal([102m, 103m], second.Offers.Select(o => o.Price));
        Assert.Equal([104m], third.Offers.Select(o => o.Price));
        Assert.Null(third.NextCursor);

        _time.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(service.NextPage(first.NextCursor!, 2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64 !!")]
    [InlineData("aGVsbG8")]
    public void Malformed_cursors_are_rejected(string cursor) => Assert.Null(Service().NextPage(cursor, 10));
}
