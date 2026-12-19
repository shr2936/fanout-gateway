using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FakeProviders;
using FanoutGateway.Quotes;
using FanoutGateway.Telemetry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace FanoutGateway.Tests;

/// <summary>Both real applications in process, joined by the test server's handler instead of sockets.</summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    private const string Search = "/api/quotes?origin=lhr&destination=JFK&date=2027-03-01";

    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly WebApplicationFactory<FakeProvidersMarker> _fakes = new();
    private readonly List<WebApplicationFactory<GatewayMarker>> _gateways = [];
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _admin = _fakes.CreateClient();
        foreach (var name in new[] { "aurora", "borealis", "cirrus", "drift" })
            await Configure(name, new FaultProfile { MedianMs = 1, Sigma = 0 });
    }

    public async Task DisposeAsync()
    {
        foreach (var gateway in _gateways) await gateway.DisposeAsync();
        await _fakes.DisposeAsync();
    }

    private async Task Configure(string provider, FaultProfile profile) =>
        (await _admin.PutAsJsonAsync($"/admin/providers/{provider}", profile)).EnsureSuccessStatusCode();

    private HttpClient Gateway(params (string Key, string Value)[] settings)
    {
        var factory = new WebApplicationFactory<GatewayMarker>().WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            builder.ConfigureServices(services => services.AddHttpClient("providers")
                .ConfigurePrimaryHttpMessageHandler(() => _fakes.Server.CreateHandler()));
        });
        _gateways.Add(factory);
        return factory.CreateClient();
    }

    private static async Task<QuoteResponse> Get(HttpClient client, string url) =>
        (await client.GetFromJsonAsync<QuoteResponse>(url, Json))!;

    [Fact]
    public async Task Search_merges_providers_and_pages_through_every_offer_once()
    {
        var client = Gateway();

        var page = await Get(client, Search + "&limit=7");
        var offers = page.Offers.ToList();
        for (var cursor = page.NextCursor; cursor is not null;)
        {
            var next = await Get(client, $"/api/quotes?limit=7&cursor={cursor}");
            offers.AddRange(next.Offers);
            cursor = next.NextCursor;
        }

        Assert.False(page.Partial);
        Assert.Equal(4, page.Providers.Count);
        Assert.Equal(page.Total, offers.Count);
        Assert.Equal(offers.Count, offers.Select(o => o.FlightNumber).Distinct().Count());
        Assert.Equal(offers.Select(o => o.Price).Order(), offers.Select(o => o.Price));
        Assert.Contains(offers, o => o.Providers.Count > 1);
    }

    [Fact]
    public async Task A_hung_provider_yields_a_partial_answer_within_its_timeout()
    {
        await Configure("drift", new FaultProfile { Outage = "hang" });
        var client = Gateway(("Gateway:Providers:3:TimeoutMs", "300"));

        var response = await Get(client, Search);

        Assert.True(response.Partial);
        Assert.Equal(ProviderStatus.Timeout, response.Providers.Single(p => p.Name == "drift").Status);
        Assert.NotEmpty(response.Offers);
    }

    [Fact]
    public async Task When_every_provider_is_down_the_answer_is_503()
    {
        foreach (var name in new[] { "aurora", "borealis", "cirrus", "drift" })
            await Configure(name, new FaultProfile { Outage = "errors" });

        var response = await Gateway().GetAsync(Search);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/quotes?origin=L1R&destination=JFK&date=2027-03-01")]
    [InlineData("/api/quotes?origin=LHR&destination=JFK&date=tomorrow")]
    [InlineData(Search + "&limit=1000")]
    public async Task Bad_input_is_rejected(string url) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await Gateway().GetAsync(url)).StatusCode);

    [Fact]
    public async Task Unknown_cursor_is_gone() =>
        Assert.Equal(HttpStatusCode.Gone, (await Gateway().GetAsync("/api/quotes?cursor=aGVsbG8")).StatusCode);

    [Fact]
    public async Task Clients_over_their_rate_get_429_with_retry_after()
    {
        var client = Gateway(("Gateway:RateLimit:Burst", "2"), ("Gateway:RateLimit:PermitsPerSecond", "1"));

        var statuses = new List<HttpResponseMessage>();
        for (var i = 0; i < 6; i++) statuses.Add(await client.GetAsync(Search));

        var rejected = statuses.First(r => r.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.NotNull(rejected.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, statuses[0].StatusCode);
    }

    [Fact]
    public async Task Requests_show_up_in_metrics_stats_and_traces()
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == GatewayMetrics.Name,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                lock (spans) spans.Add(span);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var client = Gateway();

        await Get(client, Search);
        await Get(client, Search);
        var metrics = await client.GetStringAsync("/metrics");
        var stats = (await client.GetFromJsonAsync<StatsSnapshot>("/api/stats", Json))!;
        var dashboard = await client.GetStringAsync("/dashboard");

        Assert.Contains("gateway_request_duration_seconds_bucket", metrics);
        Assert.Contains("gateway_provider_attempts_total", metrics);
        Assert.Contains("gateway_breaker_state", metrics);
        Assert.Equal(2, stats.Requests);
        Assert.Equal(1, stats.CacheHits);
        Assert.All(stats.Providers, p => Assert.Equal(1, p.Calls));
        Assert.Contains("fanout-gateway", dashboard);
        lock (spans)
        {
            Assert.Contains(spans, s => s.OperationName == "provider aurora");
            Assert.Contains(spans, s => s.OperationName == "attempt aurora");
        }
    }
}
