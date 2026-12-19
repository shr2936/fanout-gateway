namespace FanoutGateway.Quotes;

/// <summary>Fans one query out to every provider under a shared latency budget and merges what came back.</summary>
public sealed class Aggregator(IReadOnlyList<ProviderGate> gates, TimeSpan budget, TimeProvider time)
{
    public IReadOnlyList<ProviderGate> Gates => gates;

    public async Task<Aggregate> FetchAsync(QuoteQuery query, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(budget, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);

        var results = await Task.WhenAll(gates.Select(g => g.FetchAsync(query, linked.Token, ct)));

        var offers = Deduplicate(results.SelectMany(r => r.Fares.Select(f => (r.Report.Name, Fare: f))));
        return new Aggregate(offers, [.. results.Select(r => r.Report)]);
    }

    /// <summary>The same flight, departure and cabin from several providers is one offer at the lowest price.</summary>
    public static IReadOnlyList<Offer> Deduplicate(IEnumerable<(string Provider, Fare Fare)> fares) =>
    [
        .. fares
            .GroupBy(x => (x.Fare.Carrier, x.Fare.FlightNumber, x.Fare.Departure, x.Fare.Cabin, x.Fare.Currency))
            .Select(group =>
            {
                var best = group.OrderBy(x => x.Fare.Price).ThenBy(x => x.Provider, StringComparer.Ordinal).First();
                var providers = group.Select(x => x.Provider).Distinct().Order(StringComparer.Ordinal).ToList();
                var f = best.Fare;
                return new Offer(
                    f.Carrier, f.FlightNumber, f.Departure, f.Cabin, f.Price, f.Currency, best.Provider, providers);
            })
            .OrderBy(o => o.Price)
            .ThenBy(o => o.Departure)
            .ThenBy(o => o.Carrier, StringComparer.Ordinal)
            .ThenBy(o => o.FlightNumber, StringComparer.Ordinal)
            .ThenBy(o => o.Cabin, StringComparer.Ordinal)
    ];
}
