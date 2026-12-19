namespace FanoutGateway.Resilience;

/// <summary>
/// Token bucket fed by traffic instead of time: every primary call deposits <c>ratio</c> tokens,
/// every retry or hedge spends one. Starts full so a quiet service can still retry.
/// </summary>
public sealed class ExtraLoadBudget(double ratio)
{
    public const double Capacity = 10;

    private readonly Lock _gate = new();
    private double _tokens = Capacity;

    public void OnPrimaryCall()
    {
        lock (_gate) _tokens = Math.Min(Capacity, _tokens + ratio);
    }

    public bool TrySpend()
    {
        lock (_gate)
        {
            if (_tokens < 1) return false;
            _tokens -= 1;
            return true;
        }
    }
}
