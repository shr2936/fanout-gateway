using System.Net;
using System.Net.Http.Json;
using FanoutGateway.Resilience;

namespace FanoutGateway.Quotes;

public sealed class HttpProviderClient(string name, string baseUrl, HttpClient http) : IProviderClient
{
    public string Name => name;

    public async Task<IReadOnlyList<Fare>> FetchAsync(QuoteQuery query, CancellationToken ct)
    {
        var url = $"{baseUrl.TrimEnd('/')}/quotes?origin={query.Origin}&destination={query.Destination}" +
                  $"&date={query.Date:yyyy-MM-dd}";
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (response.StatusCode >= HttpStatusCode.InternalServerError
                || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
                throw new TransientException($"{name} returned {(int)response.StatusCode}");

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<List<Fare>>(ct) ?? [];
        }
        catch (HttpRequestException e) when (e.StatusCode is null)
        {
            throw new TransientException($"{name} is unreachable", e);
        }
    }
}
