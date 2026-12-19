using System.Collections.Concurrent;
using FakeProviders;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

var providers = new ConcurrentDictionary<string, ProviderState>(StringComparer.OrdinalIgnoreCase);
string[] names = ["aurora", "borealis", "cirrus", "drift"];
for (var i = 0; i < names.Length; i++)
    providers[names[i]] = new ProviderState(seed: 1000 + i);

app.MapGet("/providers/{name}/quotes",
    async (string name, string origin, string destination, DateOnly date, CancellationToken ct) =>
    {
        if (!providers.TryGetValue(name, out var state))
            return Results.NotFound();

        var (profile, delay, error) = state.NextCall();
        if (profile.Outage == "errors")
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

        try
        {
            await Task.Delay(profile.Outage == "hang" ? Timeout.InfiniteTimeSpan : delay, ct);
        }
        catch (OperationCanceledException)
        {
            return Results.Empty; // the gateway gave up, or this was the losing hedge
        }

        return error
            ? Results.StatusCode(StatusCodes.Status500InternalServerError)
            : Results.Ok(SyntheticFares.For(name, origin, destination, date));
    });

app.MapGet("/admin/providers", () => providers.OrderBy(p => p.Key)
    .ToDictionary(p => p.Key, p => new { p.Value.Calls, p.Value.Profile }));

// Replaces the profile, reseeds the generator and zeroes the call counter.
app.MapPut("/admin/providers/{name}", (string name, FaultProfile profile, int? seed) =>
{
    if (!providers.TryGetValue(name, out var state))
        return Results.NotFound();
    if (profile.Outage is not ("none" or "errors" or "hang"))
        return Results.BadRequest("outage must be none, errors or hang");
    state.Configure(profile, seed ?? Random.Shared.Next());
    return Results.NoContent();
});

app.Run();

/// <summary>Lets tests host this application.</summary>
public sealed class FakeProvidersMarker;
