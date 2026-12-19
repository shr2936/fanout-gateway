namespace FakeProviders;

public sealed class ProviderState(int seed)
{
    private readonly Lock _gate = new();
    private Random _random = new(seed);
    private long _calls;

    public FaultProfile Profile { get; private set; } = new();
    public long Calls => Interlocked.Read(ref _calls);

    public void Configure(FaultProfile profile, int newSeed)
    {
        lock (_gate)
        {
            Profile = profile;
            _random = new Random(newSeed);
            Interlocked.Exchange(ref _calls, 0);
        }
    }

    /// <summary>Draws the fate of one call. Each call is sampled independently, so a hedge can win.</summary>
    public (FaultProfile Profile, TimeSpan Delay, bool Error) NextCall()
    {
        Interlocked.Increment(ref _calls);
        lock (_gate)
        {
            var p = Profile;
            var error = _random.NextDouble() < p.ErrorRate;
            var tail = _random.NextDouble() < p.TailRate;
            // Box-Muller: two uniforms to one standard normal.
            var z = Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble());
            var ms = tail ? p.TailMs : p.MedianMs * Math.Exp(p.Sigma * z);
            return (p, TimeSpan.FromMilliseconds(ms), error);
        }
    }
}
