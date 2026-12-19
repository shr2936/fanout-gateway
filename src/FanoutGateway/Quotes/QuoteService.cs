using System.Buffers.Text;
using System.Text;
using FanoutGateway.Telemetry;

namespace FanoutGateway.Quotes;

public enum CacheOutcome { Miss, Hit, Coalesced }

/// <summary>A result set frozen at fetch time, so that later pages are consistent with the first.</summary>
public sealed record Snapshot(string Id, Aggregate Result);

public sealed record Page(Snapshot Snapshot, IReadOnlyList<Offer> Offers, string? NextCursor, CacheOutcome Cache);

public sealed class QuoteService(
    Aggregator aggregator, GatewayOptions options, TimeProvider time, GatewayMetrics metrics)
{
    private readonly TtlCache<Snapshot> _cache = new(options.Cache.MaxEntries, time);
    private readonly TtlCache<Snapshot> _snapshots = new(options.Cache.MaxEntries, time);
    private readonly Coalescer<Snapshot> _coalescer = new();

    public async Task<Page> SearchAsync(QuoteQuery query, int limit, CancellationToken ct)
    {
        var (snapshot, outcome) = await LoadAsync(query, ct);
        metrics.CacheLookup(outcome);
        return Slice(snapshot, 0, limit, outcome);
    }

    /// <returns>Null if the cursor is malformed or its snapshot has expired.</returns>
    public Page? NextPage(string cursor, int limit)
    {
        if (!TryDecodeCursor(cursor, out var id, out var offset) || _snapshots.Get(id) is not { } snapshot)
            return null;
        return Slice(snapshot, offset, limit, CacheOutcome.Hit);
    }

    private async Task<(Snapshot, CacheOutcome)> LoadAsync(QuoteQuery query, CancellationToken ct)
    {
        var key = query.CacheKey;
        if (options.Cache.Enabled && _cache.Get(key) is { } cached)
            return (cached, CacheOutcome.Hit);

        if (!options.Coalescing.Enabled)
            return (await FetchAndStoreAsync(query, ct), CacheOutcome.Miss);

        var (snapshot, joined) = await _coalescer.RunAsync(
            key,
            // Re-check: a flight that finished between our miss and this call has already filled the cache.
            () => options.Cache.Enabled && _cache.Get(key) is { } fresh
                ? Task.FromResult(fresh)
                : FetchAndStoreAsync(query, CancellationToken.None),
            ct);
        return (snapshot, joined ? CacheOutcome.Coalesced : CacheOutcome.Miss);
    }

    private async Task<Snapshot> FetchAndStoreAsync(QuoteQuery query, CancellationToken ct)
    {
        var result = await aggregator.FetchAsync(query, ct);
        var snapshot = new Snapshot(Guid.NewGuid().ToString("N"), result);

        // Total failures are not cached: the next request should try again.
        if (!result.IsFailed)
        {
            _snapshots.Set(snapshot.Id, snapshot, TimeSpan.FromMilliseconds(options.Cache.SnapshotTtlMs));
            var ttl = result.IsPartial ? options.Cache.PartialTtlMs : options.Cache.TtlMs;
            if (options.Cache.Enabled)
                _cache.Set(query.CacheKey, snapshot, TimeSpan.FromMilliseconds(ttl));
        }

        return snapshot;
    }

    private static Page Slice(Snapshot snapshot, int offset, int limit, CacheOutcome outcome)
    {
        var all = snapshot.Result.Offers;
        var offers = all.Skip(offset).Take(limit).ToList();
        var next = offset + offers.Count < all.Count ? EncodeCursor(snapshot.Id, offset + offers.Count) : null;
        return new Page(snapshot, offers, next, outcome);
    }

    public static string EncodeCursor(string snapshotId, int offset) =>
        Base64Url.EncodeToString(Encoding.ASCII.GetBytes($"{snapshotId}:{offset}"));

    public static bool TryDecodeCursor(string cursor, out string snapshotId, out int offset)
    {
        snapshotId = "";
        offset = 0;
        if (cursor.Length > 200 || !Base64Url.IsValid(cursor))
            return false;

        var parts = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(cursor)).Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out offset) || offset < 0)
            return false;

        snapshotId = parts[0];
        return true;
    }
}
