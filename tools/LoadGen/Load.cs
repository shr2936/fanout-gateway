using System.Diagnostics;
using System.Net.Http.Json;

namespace LoadGen;

/// <summary>What the generator asks for: a fixed arrival rate over either unique or a few hot searches.</summary>
public sealed record Workload(int RequestsPerSecond, int HotKeys = 0);

public sealed record Sample(double LatencyMs, bool Error, bool Partial, double LagMs);

public static class Load
{
    private sealed record Response(bool Partial);

    /// <summary>
    /// Open-loop load: requests are sent on a fixed schedule whether or not earlier ones have returned.
    /// A closed loop would slow down with the server and hide exactly the stalls being measured.
    /// </summary>
    public static async Task<List<Sample>> RunAsync(
        HttpClient http, Workload workload, TimeSpan duration, int seed, int firstKey = 0, CancellationToken ct = default)
    {
        var total = (int)(duration.TotalSeconds * workload.RequestsPerSecond);
        var random = new Random(seed);
        var clock = Stopwatch.StartNew();
        var inFlight = new List<Task<Sample>>(total);

        for (var i = 0; i < total; i++)
        {
            var due = TimeSpan.FromSeconds((double)i / workload.RequestsPerSecond);
            if (due - clock.Elapsed is { Ticks: > 0 } wait)
                await Task.Delay(wait, ct);

            var key = firstKey + (workload.HotKeys > 0 ? random.Next(workload.HotKeys) : i);
            inFlight.Add(SendAsync(http, key, (clock.Elapsed - due).TotalMilliseconds, ct));
        }

        return [.. await Task.WhenAll(inFlight)];
    }

    private static async Task<Sample> SendAsync(HttpClient http, int key, double lagMs, CancellationToken ct)
    {
        var url = $"/api/quotes?origin={Code(key)}&destination=ZZZ&date=2027-03-01&limit=10";
        var started = Stopwatch.GetTimestamp();
        var error = true;
        var partial = false;
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (response.IsSuccessStatusCode)
            {
                partial = (await response.Content.ReadFromJsonAsync<Response>(ct))!.Partial;
                error = false;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // counted as an error
        }

        return new Sample(Stopwatch.GetElapsedTime(started).TotalMilliseconds, error, partial, lagMs);
    }

    private static string Code(int n) =>
        new([(char)('A' + n / 676 % 26), (char)('A' + n / 26 % 26), (char)('A' + n % 26)]);

    public static double Percentile(IEnumerable<double> values, double p)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];
    }
}
