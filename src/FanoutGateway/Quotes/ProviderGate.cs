using System.Diagnostics;
using FanoutGateway.Resilience;
using FanoutGateway.Telemetry;

namespace FanoutGateway.Quotes;

/// <summary>Everything that guards one provider: its breaker, extra-load budget and timeout.</summary>
public sealed class ProviderGate
{
    private readonly IProviderClient _client;
    private readonly TimeSpan _timeout;
    private readonly ResilientCall _call;
    private readonly TimeProvider _time;
    private readonly GatewayMetrics _metrics;

    public ProviderGate(
        IProviderClient client, TimeSpan timeout, GatewayOptions options, TimeProvider time, GatewayMetrics metrics)
    {
        _client = client;
        _timeout = timeout;
        _time = time;
        _metrics = metrics;
        Breaker = new CircuitBreaker(options.Breaker, time);
        _call = new ResilientCall(options.Retry, options.Hedging, new ExtraLoadBudget(options.Retry.ExtraLoadRatio), time);
    }

    public string Name => _client.Name;
    public CircuitBreaker Breaker { get; }

    /// <summary>Never throws for provider trouble; the report says what happened.</summary>
    /// <param name="budget">Cancelled when the overall latency budget runs out, or with the caller.</param>
    /// <param name="caller">Cancelled only when whoever asked has gone away.</param>
    public async Task<(ProviderReport Report, IReadOnlyList<Fare> Fares)> FetchAsync(
        QuoteQuery query, CancellationToken budget, CancellationToken caller)
    {
        using var activity = GatewayMetrics.Tracing.StartActivity($"provider {Name}");
        var started = _time.GetTimestamp();
        IReadOnlyList<Fare> fares = [];
        ProviderStatus status;

        if (!Breaker.TryEnter(out var ticket))
        {
            status = ProviderStatus.BreakerOpen;
        }
        else
        {
            using var timeout = new CancellationTokenSource(_timeout, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, budget);
            try
            {
                fares = await _call.ExecuteAsync((kind, ct) => AttemptAsync(query, kind, ct), linked.Token);
                status = ProviderStatus.Ok;
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested)
            {
                Breaker.Abandon(ticket);
                throw;
            }
            catch (OperationCanceledException)
            {
                status = timeout.IsCancellationRequested ? ProviderStatus.Timeout : ProviderStatus.BudgetExceeded;
            }
            catch (Exception e)
            {
                status = ProviderStatus.Error;
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            }

            Breaker.Record(ticket, status == ProviderStatus.Ok);
        }

        var elapsed = _time.GetElapsedTime(started);
        activity?.SetTag("provider.status", status.ToString());
        _metrics.ProviderFinished(Name, status, elapsed);
        return (new ProviderReport(Name, status, Math.Round(elapsed.TotalMilliseconds, 1), fares.Count), fares);
    }

    private async Task<IReadOnlyList<Fare>> AttemptAsync(QuoteQuery query, AttemptKind kind, CancellationToken ct)
    {
        using var activity = GatewayMetrics.Tracing.StartActivity($"attempt {Name}");
        activity?.SetTag("attempt.kind", kind.ToString());
        _metrics.AttemptStarted(Name, kind);
        return await _client.FetchAsync(query, ct);
    }
}
