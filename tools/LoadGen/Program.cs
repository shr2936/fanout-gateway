using System.Globalization;
using LoadGen;

const string Usage = """
    Usage:
      loadgen bench [--reps 5] [--seconds 30] [--scenario hedging|coalescing|breaker-hang|breaker-errors]
          Starts its own fake providers (port 8122) and gateway (port 8123) from the Release build
          and compares each feature off and on.
      loadgen load [--url http://localhost:8120] [--rps 40] [--seconds 60] [--keys 0]
          Sends traffic to a gateway that is already running. --keys 0 makes every search unique.
    """;

var options = new Dictionary<string, string>();
for (var i = 1; i + 1 < args.Length; i += 2)
    options[args[i].TrimStart('-')] = args[i + 1];
int Number(string name, int fallback) =>
    options.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;

switch (args.FirstOrDefault())
{
    case "bench":
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "FanoutGateway.slnx")))
            root = root.Parent;
        if (root is null) throw new InvalidOperationException("Run from inside the repository.");
        await Bench.RunAsync(root.FullName, Number("reps", 5), Number("seconds", 30), options.GetValueOrDefault("scenario"));
        return 0;

    case "load":
        using (var http = new HttpClient { BaseAddress = new Uri(options.GetValueOrDefault("url", "http://localhost:8120")) })
        {
            // The gateway rate limits by client address; stay under its default of 50 req/s or expect 429s.
            var samples = await Load.RunAsync(
                http, new Workload(Number("rps", 40), Number("keys", 0)), TimeSpan.FromSeconds(Number("seconds", 60)), seed: 1);
            var latencies = samples.Select(s => s.LatencyMs).ToList();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"requests={samples.Count} errors={samples.Count(s => s.Error)} partial={samples.Count(s => s.Partial)} " +
                $"p50={Load.Percentile(latencies, 0.5):F0}ms p95={Load.Percentile(latencies, 0.95):F0}ms p99={Load.Percentile(latencies, 0.99):F0}ms"));
        }

        return 0;

    default:
        Console.WriteLine(Usage);
        return 1;
}
