namespace FakeProviders;

public sealed record Fare(
    string Carrier, string FlightNumber, DateTime Departure, string Cabin, decimal Price, string Currency);

/// <summary>
/// Made-up fares. Every provider draws from the same schedule for a route and day (so results overlap and
/// need de-duplicating) but quotes its own price. Carriers are fictional.
/// </summary>
public static class SyntheticFares
{
    private static readonly string[] Carriers = ["ZX", "QV", "JN", "KM"];

    public static List<Fare> For(string provider, string origin, string destination, DateOnly date)
    {
        var route = $"{origin}-{destination}-{date:yyyy-MM-dd}";
        var schedule = new Random(StableHash(route));
        var pricing = new Random(StableHash(route + provider));
        var fares = new List<Fare>();

        for (var i = 0; i < 40; i++)
        {
            var carrier = Carriers[schedule.Next(Carriers.Length)];
            var departure = date.ToDateTime(new TimeOnly(schedule.Next(5, 23), schedule.Next(12) * 5));
            var basePrice = schedule.Next(60, 600);
            var price = Math.Round((decimal)(basePrice * (0.9 + pricing.NextDouble() * 0.25)), 2);
            // Each provider sells only part of the schedule.
            if (pricing.NextDouble() < 0.6)
                fares.Add(new Fare(carrier, $"{carrier}{100 + i}", departure, "economy", price, "EUR"));
        }

        return fares;
    }

    // string.GetHashCode is randomised per process; the data must be the same on every run.
    private static int StableHash(string text)
    {
        var hash = 2166136261u;
        foreach (var c in text)
            hash = (hash ^ c) * 16777619u;
        return (int)hash;
    }
}
