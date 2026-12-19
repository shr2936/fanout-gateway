using System.Diagnostics;
using System.Diagnostics.Metrics;
using FanoutGateway.Quotes;
using FanoutGateway.Resilience;

namespace FanoutGateway.Telemetry;

/// <summary>All custom instruments and the trace source. OpenTelemetry and the dashboard both listen here.</summary>
public sealed class GatewayMetrics
{
    public const string Name = "FanoutGateway";
    public static readonly ActivitySource Tracing = new(Name);

    // Seconds, dense where a fan-out with a sub-second budget actually lands.
    private static readonly InstrumentAdvice<double> Latency = new()
    {
        HistogramBucketBoundaries =
            [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.15, 0.2, 0.3, 0.4, 0.5, 0.75, 1, 1.5, 2.5, 5],
    };

    private readonly Meter _meter;
    private readonly Histogram<double> _request;
    private readonly Histogram<double> _provider;
    private readonly Counter<long> _attempts;
    private readonly Counter<long> _cache;

    public GatewayMetrics(IMeterFactory factory)
    {
        _meter = factory.Create(Name);
        _request = _meter.CreateHistogram("gateway.request.duration", "s", "Quote request latency", advice: Latency);
        _provider = _meter.CreateHistogram(
            "gateway.provider.duration", "s", "Provider call latency including retries and hedges", advice: Latency);
        _attempts = _meter.CreateCounter<long>("gateway.provider.attempts", description: "Physical calls to providers");
        _cache = _meter.CreateCounter<long>("gateway.cache.lookups", description: "Result cache outcomes");
    }

    public void ObserveBreakers(IReadOnlyList<ProviderGate> gates) =>
        _meter.CreateObservableGauge(
            "gateway.breaker.state",
            () => gates.Select(g => new Measurement<int>(
                (int)g.Breaker.State, new KeyValuePair<string, object?>("provider", g.Name))),
            description: "0 closed, 1 open, 2 half-open");

    public void RequestFinished(string outcome, TimeSpan elapsed) =>
        _request.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));

    public void ProviderFinished(string provider, ProviderStatus status, TimeSpan elapsed) =>
        _provider.Record(elapsed.TotalSeconds, new("provider", provider), new("status", status.ToString()));

    public void AttemptStarted(string provider, AttemptKind kind) =>
        _attempts.Add(1, new("provider", provider), new("kind", kind.ToString()));

    public void CacheLookup(CacheOutcome outcome) =>
        _cache.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()));
}
