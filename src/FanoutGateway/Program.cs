using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FanoutGateway;
using FanoutGateway.Quotes;
using FanoutGateway.Telemetry;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("Gateway"));
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<GatewayOptions>>().Value);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GatewayMetrics>();
builder.Services.AddSingleton<LiveStats>();

// Our own timeouts govern; HttpClient's 100 s default would only confuse matters.
builder.Services.AddHttpClient("providers", c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<GatewayOptions>();
    var time = sp.GetRequiredService<TimeProvider>();
    var metrics = sp.GetRequiredService<GatewayMetrics>();
    var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("providers");
    var gates = options.Providers
        .Select(p => new ProviderGate(
            new HttpProviderClient(p.Name, p.Url, http), TimeSpan.FromMilliseconds(p.TimeoutMs), options, time, metrics))
        .ToList();
    metrics.ObserveBreakers(gates);
    return new Aggregator(gates, TimeSpan.FromMilliseconds(options.BudgetMs), time);
});
builder.Services.AddSingleton<QuoteService>();

builder.Services.AddRateLimiter(_ => { });
builder.Services.AddOptions<RateLimiterOptions>().Configure<GatewayOptions>((limiter, options) =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.OnRejected = (context, _) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "1";
        return ValueTask.CompletedTask;
    };
    limiter.AddPolicy(QuoteEndpoints.RateLimitPolicy, http => !options.RateLimit.Enabled
        ? RateLimitPartition.GetNoLimiter("off")
        : RateLimitPartition.GetTokenBucketLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = options.RateLimit.Burst,
                TokensPerPeriod = options.RateLimit.PermitsPerSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
            }));
});

var telemetry = builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("fanout-gateway"))
    .WithMetrics(m => m
        .AddMeter(GatewayMetrics.Name)
        .AddMeter("System.Runtime")
        .AddPrometheusExporter())
    .WithTracing(t => t
        .AddSource(GatewayMetrics.Name)
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation());
if (!string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
    telemetry.WithTracing(t => t.AddOtlpExporter()).WithMetrics(m => m.AddOtlpExporter());

var app = builder.Build();
// Subscribe before the first request so the dashboard misses nothing.
app.Services.GetRequiredService<LiveStats>();


app.UseStaticFiles();
app.UseRateLimiter();
app.MapPrometheusScrapingEndpoint("/metrics");
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/", () => Results.Redirect("/dashboard"));
app.MapGet("/dashboard", (IWebHostEnvironment env) =>
    Results.Stream(env.WebRootFileProvider.GetFileInfo("dashboard.html").CreateReadStream(), "text/html"));
app.MapGet("/api/stats", (LiveStats stats, Aggregator aggregator) => stats.Snapshot(aggregator.Gates));
app.MapQuotes();
app.Run();

/// <summary>Lets tests host this application.</summary>
public sealed class GatewayMarker;
