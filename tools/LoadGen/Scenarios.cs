namespace LoadGen;

/// <summary>Mirrors the fake provider's admin payload.</summary>
public sealed record Faults(
    double MedianMs = 40, double Sigma = 0.3, double TailRate = 0, double TailMs = 600,
    double ErrorRate = 0, string Outage = "none");

/// <summary>One A/B comparison. Exactly one gateway setting differs between the two variants.</summary>
public sealed record Scenario(
    string Key,
    string Title,
    string Conditions,
    Workload Workload,
    Faults Healthy,
    Faults? FaultyDrift,
    Dictionary<string, string> Settings,
    string Toggle)
{
    public static readonly string[] Providers = ["aurora", "borealis", "cirrus", "drift"];

    public static readonly Scenario[] All =
    [
        new("hedging", "Hedged requests vs a slow tail",
            "All 4 providers: log-normal median 40 ms, 5% of calls take 600 ms. 50 req/s, every search unique. " +
            "Hedge delay 150 ms.",
            new Workload(50),
            Healthy: new Faults(TailRate: 0.05),
            FaultyDrift: null,
            Settings: [],
            Toggle: "Gateway__Hedging__Enabled"),

        new("coalescing", "Request coalescing vs a cache stampede",
            "All 4 providers: median 200 ms. 200 req/s over 5 hot searches, cache TTL 1 s. " +
            "Hedging off in both variants.",
            new Workload(200, HotKeys: 5),
            Healthy: new Faults(MedianMs: 200),
            FaultyDrift: null,
            Settings: new() { ["Gateway__Hedging__Enabled"] = "false", ["Gateway__Cache__TtlMs"] = "1000" },
            Toggle: "Gateway__Coalescing__Enabled"),

        new("breaker-hang", "Circuit breaker vs a hung provider",
            "1 of 4 providers stops answering at the start of the run (800 ms provider timeout); the others: " +
            "median 40 ms. 50 req/s, unique searches. Hedging off in both variants.",
            new Workload(50),
            Healthy: new Faults(),
            FaultyDrift: new Faults(Outage: "hang"),
            Settings: new() { ["Gateway__Hedging__Enabled"] = "false" },
            Toggle: "Gateway__Breaker__Enabled"),

        new("breaker-errors", "Circuit breaker vs a fast-failing provider",
            "1 of 4 providers answers 503 at once from the start of the run; the others: median 40 ms. " +
            "50 req/s, unique searches. Hedging off in both variants.",
            new Workload(50),
            Healthy: new Faults(),
            FaultyDrift: new Faults(Outage: "errors"),
            Settings: new() { ["Gateway__Hedging__Enabled"] = "false" },
            Toggle: "Gateway__Breaker__Enabled"),
    ];
}
