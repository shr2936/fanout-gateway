using System.Globalization;
using FanoutGateway.Quotes;
using FanoutGateway.Telemetry;

namespace FanoutGateway;

public sealed record QuoteResponse(
    bool Partial, CacheOutcome Cache, int Total, IReadOnlyList<Offer> Offers, string? NextCursor,
    IReadOnlyList<ProviderReport> Providers);

public static class QuoteEndpoints
{
    public const string RateLimitPolicy = "per-client";
    private const int MaxLimit = 100;

    public static void MapQuotes(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/quotes", SearchAsync).RequireRateLimiting(RateLimitPolicy);

    private static async Task<IResult> SearchAsync(
        string? origin, string? destination, string? date, string? cursor, int? limit,
        QuoteService quotes, GatewayMetrics metrics, TimeProvider time, CancellationToken ct)
    {
        var pageSize = limit ?? 20;
        if (pageSize is < 1 or > MaxLimit)
            return Invalid("limit", $"must be between 1 and {MaxLimit}");

        if (cursor is not null)
        {
            return quotes.NextPage(cursor, pageSize) is { } next
                ? Results.Ok(ToResponse(next))
                : Results.Problem("Cursor is invalid or has expired; search again.", statusCode: StatusCodes.Status410Gone);
        }

        // Validated strictly because these values are forwarded into provider URLs and cache keys.
        if (!IsAirport(origin)) return Invalid("origin", "must be a 3-letter airport code");
        if (!IsAirport(destination)) return Invalid("destination", "must be a 3-letter airport code");
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return Invalid("date", "must be yyyy-MM-dd");

        var started = time.GetTimestamp();
        var query = new QuoteQuery(origin!.ToUpperInvariant(), destination!.ToUpperInvariant(), day);
        var page = await quotes.SearchAsync(query, pageSize, ct);
        var result = page.Snapshot.Result;
        metrics.RequestFinished(
            result.IsFailed ? "failed" : result.IsPartial ? "partial" : "complete", time.GetElapsedTime(started));

        return result.IsFailed
            ? Results.Problem(
                "No provider answered.", statusCode: StatusCodes.Status503ServiceUnavailable,
                extensions: new Dictionary<string, object?> { ["providers"] = result.Providers })
            : Results.Ok(ToResponse(page));
    }

    private static QuoteResponse ToResponse(Page page) => new(
        page.Snapshot.Result.IsPartial, page.Cache, page.Snapshot.Result.Offers.Count,
        page.Offers, page.NextCursor, page.Snapshot.Result.Providers);

    private static bool IsAirport(string? code) => code is { Length: 3 } && code.All(char.IsAsciiLetter);

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
}
