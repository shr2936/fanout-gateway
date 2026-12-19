using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.NetworkInformation;

namespace LoadGen;

/// <summary>Runs a built service as a child process and stops exactly that process afterwards.</summary>
public sealed class ServerProcess : IAsyncDisposable
{
    private readonly Process _process;

    public HttpClient Http { get; }

    private readonly int _port;

    private ServerProcess(Process process, HttpClient http, int port) =>
        (_process, Http, _port) = (process, http, port);

    public static async Task<ServerProcess> StartAsync(
        string root, string project, int port, IReadOnlyDictionary<string, string> environment, string readyPath)
    {
        var directory = Path.Combine(root, "src", project);
        // The app host executable, so no assumption that `dotnet` is on PATH.
        var executable = Path.Combine(
            directory, "bin", "Release", "net10.0", project + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (!File.Exists(executable))
            throw new InvalidOperationException($"{executable} is missing. Run: dotnet build -c Release");

        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        if (IsListening(port))
            throw new InvalidOperationException($"Something is already listening on port {port}.");

        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory };
        start.ArgumentList.Add($"--urls=http://localhost:{port}");
        start.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Warning";
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        var server = new ServerProcess(Process.Start(start)!, http, port);
        for (var attempt = 0; attempt < 150; attempt++)
        {
            if (server._process.HasExited) break;
            // Checking the socket table first avoids Windows' slow refused-connection retries.
            if (IsListening(port) && await RespondsAsync(http, readyPath)) return server;
            await Task.Delay(200);
        }

        await server.DisposeAsync();
        throw new InvalidOperationException($"{project} did not start on port {port}.");
    }

    private static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

    private static async Task<bool> RespondsAsync(HttpClient http, string path)
    {
        try
        {
            using var response = await http.GetAsync(path);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        // The next variant reuses the port, and the OS can release it slightly after the process is gone.
        for (var i = 0; i < 100 && IsListening(_port); i++)
            await Task.Delay(100);

        _process.Dispose();
        Http.Dispose();
    }
}

public static class FakeAdmin
{
    private sealed record ProviderInfo(long Calls);

    public static async Task ConfigureAsync(HttpClient fakes, Faults healthy, Faults? faultyDrift, int seed)
    {
        for (var i = 0; i < Scenario.Providers.Length; i++)
        {
            var name = Scenario.Providers[i];
            var faults = name == "drift" && faultyDrift is not null ? faultyDrift : healthy;
            using var response = await fakes.PutAsJsonAsync($"/admin/providers/{name}?seed={seed * 100 + i}", faults);
            response.EnsureSuccessStatusCode();
        }
    }

    public static async Task<Dictionary<string, long>> CallsAsync(HttpClient fakes) =>
        (await fakes.GetFromJsonAsync<Dictionary<string, ProviderInfo>>("/admin/providers"))!
            .ToDictionary(p => p.Key, p => p.Value.Calls);
}
