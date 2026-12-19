namespace FanoutGateway.Quotes;

public sealed record QuoteQuery(string Origin, string Destination, DateOnly Date)
{
    public string CacheKey => $"{Origin}|{Destination}|{Date:yyyy-MM-dd}";
}

/// <summary>One fare as a single provider reports it.</summary>
public sealed record Fare(
    string Carrier, string FlightNumber, DateTime Departure, string Cabin, decimal Price, string Currency);

/// <summary>One itinerary after de-duplication: the cheapest price and everyone who offered it.</summary>
public sealed record Offer(
    string Carrier, string FlightNumber, DateTime Departure, string Cabin, decimal Price, string Currency,
    string CheapestProvider, IReadOnlyList<string> Providers);

public enum ProviderStatus { Ok, Error, Timeout, BudgetExceeded, BreakerOpen }

public sealed record ProviderReport(string Name, ProviderStatus Status, double ElapsedMs, int Fares);

public sealed record Aggregate(IReadOnlyList<Offer> Offers, IReadOnlyList<ProviderReport> Providers)
{
    public bool IsPartial => Providers.Any(p => p.Status != ProviderStatus.Ok);
    public bool IsFailed => Providers.All(p => p.Status != ProviderStatus.Ok);
}

public interface IProviderClient
{
    string Name { get; }
    Task<IReadOnlyList<Fare>> FetchAsync(QuoteQuery query, CancellationToken ct);
}
