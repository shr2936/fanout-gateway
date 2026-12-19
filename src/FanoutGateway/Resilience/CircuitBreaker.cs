namespace FanoutGateway.Resilience;

public enum BreakerState { Closed, Open, HalfOpen }

/// <summary>Permission to make one call. The generation ties its outcome to the state it started in.</summary>
public readonly record struct BreakerTicket(long Generation, bool IsProbe);

/// <summary>
/// Failure-ratio breaker over the last N calls. Closed -> Open when the ratio is reached;
/// Open -> HalfOpen after a cool-off; one probe decides whether to close or re-open.
/// </summary>
public sealed class CircuitBreaker(BreakerOptions options, TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Queue<bool> _window = new();
    private int _failures;
    private BreakerState _state = BreakerState.Closed;
    private long _generation;
    private long _openedAt;
    private bool _probeInFlight;

    public BreakerState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    public bool TryEnter(out BreakerTicket ticket)
    {
        lock (_gate)
        {
            ticket = default;
            if (!options.Enabled)
                return true;

            if (_state == BreakerState.Open)
            {
                if (time.GetElapsedTime(_openedAt).TotalMilliseconds < options.OpenMs)
                    return false;
                Transition(BreakerState.HalfOpen);
            }

            if (_state == BreakerState.HalfOpen)
            {
                if (_probeInFlight)
                    return false;
                _probeInFlight = true;
                ticket = new BreakerTicket(_generation, IsProbe: true);
                return true;
            }

            ticket = new BreakerTicket(_generation, IsProbe: false);
            return true;
        }
    }

    public void Record(BreakerTicket ticket, bool success)
    {
        lock (_gate)
        {
            // A slow call that started before the breaker tripped says nothing about the provider now.
            if (!options.Enabled || ticket.Generation != _generation)
                return;

            if (ticket.IsProbe)
            {
                if (success) Transition(BreakerState.Closed);
                else Open();
                return;
            }

            _window.Enqueue(success);
            if (!success) _failures++;
            if (_window.Count > options.WindowSize && !_window.Dequeue()) _failures--;

            if (_window.Count >= options.MinimumSamples && _failures >= options.FailureRatio * _window.Count)
                Open();
        }
    }

    /// <summary>For calls that ended without telling us anything (the caller gave up).</summary>
    public void Abandon(BreakerTicket ticket)
    {
        lock (_gate)
        {
            if (ticket.IsProbe && ticket.Generation == _generation)
                _probeInFlight = false;
        }
    }

    private void Open()
    {
        Transition(BreakerState.Open);
        _openedAt = time.GetTimestamp();
    }

    private void Transition(BreakerState next)
    {
        _state = next;
        _generation++;
        _probeInFlight = false;
        _window.Clear();
        _failures = 0;
    }
}
