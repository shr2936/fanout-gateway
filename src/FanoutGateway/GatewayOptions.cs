namespace FanoutGateway;

public sealed class GatewayOptions
{
    public List<ProviderOptions> Providers { get; set; } = [];

    /// <summary>Upper bound on the whole fan-out. Providers still running at this point are dropped.</summary>
    public int BudgetMs { get; set; } = 1000;

    public RetryOptions Retry { get; set; } = new();
    public HedgeOptions Hedging { get; set; } = new();
    public BreakerOptions Breaker { get; set; } = new();
    public CacheOptions Cache { get; set; } = new();
    public CoalescingOptions Coalescing { get; set; } = new();
    public RateLimitOptions RateLimit { get; set; } = new();
}

public sealed class ProviderOptions
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>Covers every attempt to this provider (first call, retries and hedge together).</summary>
    public int TimeoutMs { get; set; } = 800;
}

public sealed class RetryOptions
{
    public int MaxRetries { get; set; } = 1;
    public int BackoffMs { get; set; } = 20;

    /// <summary>
    /// Retries and hedges together may add at most this fraction of extra calls per provider,
    /// so that a struggling provider is not hit with a multiple of its normal traffic.
    /// </summary>
    public double ExtraLoadRatio { get; set; } = 0.2;
}

public sealed class HedgeOptions
{
    public bool Enabled { get; set; } = true;
    public int DelayMs { get; set; } = 150;
}

public sealed class BreakerOptions
{
    public bool Enabled { get; set; } = true;
    public int WindowSize { get; set; } = 20;
    public int MinimumSamples { get; set; } = 10;
    public double FailureRatio { get; set; } = 0.5;
    public int OpenMs { get; set; } = 5000;
}

public sealed class CacheOptions
{
    public bool Enabled { get; set; } = true;
    public int TtlMs { get; set; } = 30_000;

    /// <summary>Partial results are kept only briefly so a recovered provider shows up quickly.</summary>
    public int PartialTtlMs { get; set; } = 2000;

    public int MaxEntries { get; set; } = 10_000;

    /// <summary>How long a result set stays pageable after it was first served.</summary>
    public int SnapshotTtlMs { get; set; } = 120_000;
}

public sealed class CoalescingOptions
{
    public bool Enabled { get; set; } = true;
}

public sealed class RateLimitOptions
{
    public bool Enabled { get; set; } = true;
    public int PermitsPerSecond { get; set; } = 50;
    public int Burst { get; set; } = 100;
}
