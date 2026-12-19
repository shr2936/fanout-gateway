using System.Diagnostics.Metrics;
using FanoutGateway.Quotes;
using FanoutGateway.Resilience;

namespace FanoutGateway.Telemetry;

public sealed record ProviderStats(
    string Name, string Breaker, int Calls, int Failures, int Attempts, int Hedges, int Retries, double P95Ms);

public sealed record StatsSnapshot(
    int WindowSeconds, int Requests, double RequestsPerSecond, double P50Ms, double P95Ms, double P99Ms,
    int Partial, int Failed, int CacheHits, int CacheCoalesced, int CacheMisses, IReadOnlyList<ProviderStats> Providers);

/// <summary>
/// Rolling one-minute view for the built-in dashboard, fed by the same instruments Prometheus scrapes.
/// It keeps raw samples, which is fine for a demo's traffic and would not be for a real fleet.
/// </summary>
public sealed class LiveStats : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private const int MaxSamples = 100_000;

    private readonly record struct Sample(long At, string Instrument, double Value, string Tag1, string Tag2);

    private readonly Lock _gate = new();
    private readonly Queue<Sample> _samples = new();
    private readonly MeterListener _listener = new();
    private readonly TimeProvider _time;
    private readonly long _started;

    public LiveStats(TimeProvider time, IMeterFactory factory)
    {
        _time = time;
        _started = time.GetTimestamp();
        // The scope check keeps several hosts in one process (tests) from reading each other's meters.
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == GatewayMetrics.Name && ReferenceEquals(instrument.Meter.Scope, factory))
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i.Name, v, tags));
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i.Name, v, tags));
        _listener.Start();
    }

    private void Add(string instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var tag1 = tags.Length > 0 ? tags[0].Value?.ToString() ?? "" : "";
        var tag2 = tags.Length > 1 ? tags[1].Value?.ToString() ?? "" : "";
        lock (_gate)
        {
            _samples.Enqueue(new Sample(_time.GetTimestamp(), instrument, value, tag1, tag2));
            if (_samples.Count > MaxSamples) _samples.Dequeue();
        }
    }

    public StatsSnapshot Snapshot(IReadOnlyList<ProviderGate> gates)
    {
        Sample[] samples;
        lock (_gate)
        {
            while (_samples.TryPeek(out var old) && _time.GetElapsedTime(old.At) > Window)
                _samples.Dequeue();
            samples = [.. _samples];
        }

        var byInstrument = samples.ToLookup(s => s.Instrument);
        var requests = byInstrument["gateway.request.duration"].ToList();
        var latencies = Sorted(requests);
        var cache = byInstrument["gateway.cache.lookups"].ToList();
        var seconds = Math.Clamp(_time.GetElapsedTime(_started).TotalSeconds, 1, Window.TotalSeconds);

        var providers = gates.Select(g =>
        {
            var calls = byInstrument["gateway.provider.duration"].Where(s => s.Tag1 == g.Name).ToList();
            var attempts = byInstrument["gateway.provider.attempts"].Where(s => s.Tag1 == g.Name).ToList();
            return new ProviderStats(
                g.Name,
                g.Breaker.State.ToString(),
                calls.Count,
                calls.Count(s => s.Tag2 != nameof(ProviderStatus.Ok)),
                attempts.Count,
                attempts.Count(s => s.Tag2 == nameof(AttemptKind.Hedge)),
                attempts.Count(s => s.Tag2 == nameof(AttemptKind.Retry)),
                Percentile(Sorted(calls), 0.95));
        }).ToList();

        return new StatsSnapshot(
            (int)Window.TotalSeconds,
            requests.Count,
            Math.Round(requests.Count / seconds, 1),
            Percentile(latencies, 0.50),
            Percentile(latencies, 0.95),
            Percentile(latencies, 0.99),
            requests.Count(s => s.Tag1 == "partial"),
            requests.Count(s => s.Tag1 == "failed"),
            cache.Count(s => s.Tag1 == nameof(CacheOutcome.Hit)),
            cache.Count(s => s.Tag1 == nameof(CacheOutcome.Coalesced)),
            cache.Count(s => s.Tag1 == nameof(CacheOutcome.Miss)),
            providers);
    }

    private static double[] Sorted(IEnumerable<Sample> seconds) => [.. seconds.Select(s => s.Value * 1000).Order()];

    /// <summary>Nearest-rank percentile of an ascending array; 0 when there is no data.</summary>
    public static double Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? 0 : Math.Round(sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)], 1);

    public void Dispose() => _listener.Dispose();
}
