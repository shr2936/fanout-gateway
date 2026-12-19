namespace FakeProviders;

/// <summary>How one synthetic provider misbehaves. Changeable at runtime through the admin API.</summary>
public sealed record FaultProfile
{
    /// <summary>Median of the log-normal latency of a normal response.</summary>
    public double MedianMs { get; init; } = 40;

    /// <summary>Spread of that log-normal; 0 makes latency exactly the median.</summary>
    public double Sigma { get; init; } = 0.3;

    /// <summary>Share of responses that are stragglers, and how long those take.</summary>
    public double TailRate { get; init; }
    public double TailMs { get; init; } = 600;

    /// <summary>Share of responses that are HTTP 500.</summary>
    public double ErrorRate { get; init; }

    /// <summary>"none", "errors" (immediate 503) or "hang" (never answers).</summary>
    public string Outage { get; init; } = "none";
}
