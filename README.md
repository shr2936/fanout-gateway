# fanout-gateway

A .NET 10 aggregation gateway that asks several flaky providers for travel fares, answers within a latency budget, and measures what each protection is worth.

![Live dashboard under load](docs/images/dashboard.png)

## The problem

One search has to be answered by several suppliers. Each is sometimes slow, sometimes failing, sometimes down. Waiting for all of them makes every request as slow as the worst one: with four providers that each straggle 5% of the time, about 19% of requests hit at least one straggler. And a popular search whose cache entry expires can send hundreds of identical calls downstream at once.

The providers here are **synthetic** (`src/FakeProviders`), with configurable latency, errors and outages. Carriers and fares are made up.

## Features

| Concern | What the gateway does |
|---|---|
| Slow providers | Per-provider timeout plus an overall budget; returns partial results and says which provider was missing |
| Tail latency | Hedged requests |
| Failures | Bounded, jittered retries; retries and hedges share a per-provider extra-load budget |
| Outages | Circuit breaker (closed, open, half-open) |
| Repeated searches | TTL cache with request coalescing |
| Abuse | Token-bucket rate limit per client address |
| Result shape | De-duplication across providers; cursor paging over a frozen snapshot |
| Visibility | OpenTelemetry traces and metrics, latency histograms, `/metrics`, a live `/dashboard` |

## Architecture

```mermaid
flowchart LR
    C["Client"] --> RL["Rate limiter"]
    subgraph GW["Gateway"]
        RL --> EP["Quote endpoint"]
        EP --> QS["QuoteService: cache, coalescing, cursors"]
        QS --> AG["Aggregator: budget, de-duplication"]
        AG --> PG["ProviderGate x4: breaker, timeout"]
        PG --> RC["ResilientCall: retry, hedge"]
        AG -. "instruments" .-> T["GatewayMetrics"]
        PG -. "instruments" .-> T
        T --> LS["LiveStats: /dashboard"]
        T --> OT["OpenTelemetry: /metrics, OTLP"]
    end
    RC --> P["Fake providers (HTTP)"]
    LG["LoadGen"] --> C
    LG -- "set faults, count calls" --> P
```

One search, with a slow provider and a broken one:

```mermaid
sequenceDiagram
    participant C as Client
    participant S as QuoteService
    participant A as Aggregator
    participant P1 as Provider A (slow)
    participant P2 as Provider B (down)
    C->>S: GET /api/quotes
    S->>S: cache miss, join or start the shared fetch
    S->>A: fetch (budget starts)
    A->>P1: primary call
    A--xP2: breaker open, not called
    Note over A,P1: 150 ms without an answer
    A->>P1: hedge
    P1-->>A: hedge answers first
    A-xP1: cancel the primary
    A-->>S: offers, partial = true
    S-->>C: 200 with per-provider status
```

**How a request flows.** `QuoteService` looks in the cache. On a miss, concurrent callers for the same search share one fetch. The `Aggregator` starts the budget clock and asks every `ProviderGate` in parallel. A gate refuses immediately if its breaker is open; otherwise it runs a `ResilientCall` under the provider's timeout: a primary attempt, a hedge if that is slow, a retry if it fails transiently. Gates never throw for provider trouble, they report a status, so one bad provider cannot fail the request. Offers for the same flight, departure and cabin are merged at the lowest price, stored as a snapshot, and paged from that snapshot.

## Design decisions and trade-offs

- **Hand-written breaker, hedge and retry** instead of Polly, so the behaviour is small enough to read and runs on `TimeProvider` for deterministic tests. For production I would look first at `Microsoft.Extensions.Http.Resilience`.
- **Retries and hedges share one budget** (a burst of 10, then 20% of traffic). Without it, an outage multiplies the load on the thing that is already struggling.
- **A shared fetch ignores its callers' cancellation.** One client disconnecting must not fail the others; the budget bounds the work instead.
- **Partial results are cached briefly** (2 s against 30 s), so an outage does not disable the cache and recovery still shows up quickly. Total failures are not cached.
- **Cursors point at a stored snapshot.** Pages stay consistent while prices move. The cost is memory, and a cursor only works on the instance that issued it (expired or unknown gives 410).
- **503 only when no provider answered.** Otherwise 200 with `partial: true`, which suits search and would not suit booking.
- **All state is per process.** Cache, breaker, rate limit and snapshots would need rethinking behind a load balancer.

## Run it locally

Prerequisite: the .NET 10 SDK. Node, Docker and API keys are not needed. Run from the repository root; the commands are the same in PowerShell and in macOS/Linux shells.

```
dotnet build -c Release
```

Then in two terminals:

```
dotnet run -c Release --no-build --project src/FakeProviders
dotnet run -c Release --no-build --project src/FanoutGateway
```

- Search: <http://localhost:8120/api/quotes?origin=LHR&destination=JFK&date=2027-03-01&limit=5>
- Next page: `http://localhost:8120/api/quotes?cursor=<nextCursor>&limit=5`
- Dashboard: <http://localhost:8120/dashboard>
- Prometheus metrics: <http://localhost:8120/metrics>

The first search after startup can come back partial, or as a 503, because .NET is still compiling code on first use and that can exceed the 800 ms provider timeout. Run it again.

Send traffic from a third terminal (stay under the rate limit of 50 requests a second):

```
dotnet run -c Release --no-build --project tools/LoadGen -- load --rps 40 --seconds 90
```

Break a provider while it runs (`outage` is `none`, `errors` or `hang`):

```bash
# macOS / Linux / Git Bash
curl -X PUT http://localhost:8121/admin/providers/drift -H "Content-Type: application/json" -d '{"outage":"hang"}'
```

```powershell
# PowerShell
Invoke-RestMethod -Method Put http://localhost:8121/admin/providers/drift -ContentType application/json -Body '{"outage":"hang"}'
```

The profile also takes `medianMs`, `sigma`, `tailRate`, `tailMs` and `errorRate`. A `PUT` replaces the whole profile.

Settings live in `src/FanoutGateway/appsettings.json` and can be overridden by environment variables such as `Gateway__Hedging__Enabled=false`. To export traces and metrics over OTLP, set `OTEL_EXPORTER_OTLP_ENDPOINT`.

### Prometheus and Grafana (untested)

`deploy/` holds a Compose file, a scrape config and a Grafana dashboard. **None of it has been run**: the development machine has no Docker.

```
docker compose -f deploy/docker-compose.yml up
```

Grafana is then on <http://localhost:8124> and Prometheus on <http://localhost:8125>. If Prometheus cannot reach the gateway (likely on Linux), start the gateway with `--urls http://0.0.0.0:8120`.

## Testing

```
dotnet test -c Release
```

37 tests. The breaker, hedge, timeout, budget and cache tests use `FakeTimeProvider`, so they do not sleep to make time pass. The end-to-end tests host both real applications in one process, joined by the test server instead of sockets. The benchmark below is the run over real processes and sockets.

## Measured results

![Benchmark chart: p50, p95 and p99 with each feature off and on](docs/images/benchmark.svg)

One setting differs between "off" and "on" in each comparison. Median of 5 runs of 30 s each (min to max in brackets), after an 8 s warm-up, fresh gateway process per run, order alternating. Windows 11, 8 logical CPUs, .NET 10.0.16, everything on one machine over loopback, open-loop load. Full tables: [docs/benchmarks/results.md](docs/benchmarks/results.md); every run: [runs.json](docs/benchmarks/runs.json).

| Scenario and fault settings | Metric | Off | On |
|---|---|---|---|
| **Hedging**: 4 providers, median 40 ms, 5% of calls 600 ms, 50 req/s | p50 ms | 72 (70-74) | 75 (70-81) |
| | p95 ms | 617 (615-620) | 226 (224-240) |
| | p99 ms | 629 (624-638) | 292 (271-615) |
| | downstream calls/request | 4.00 | 4.19 |
| **Coalescing**: median 200 ms, 200 req/s on 5 hot searches, cache TTL 1 s, hedging off | p95 ms | 328 (321-330) | 257 (249-264) |
| | p99 ms | 413 (396-428) | 347 (330-348) |
| | downstream calls/request | 0.71 (0.69-0.72) | 0.08 |
| **Breaker, hung provider**: 1 of 4 never answers, 800 ms timeout, 50 req/s, hedging off | p50 ms | 817 (815-818) | 67 (65-68) |
| | p95 ms | 836 (829-854) | 133 (117-144) |
| | p99 ms | 940 (880-960) | 822 (818-1072) |
| | calls to the dead provider/request | 1.00 | 0.04 |
| **Breaker, fast failures**: 1 of 4 answers 503 at once, 50 req/s, hedging off | p50 ms | 66 (66-70) | 67 (65-68) |
| | p95 ms | 98 (95-111) | 100 (95-101) |
| | p99 ms | 131 (116-213) | 153 (125-181) |
| | calls to the dead provider/request | 1.21 | 0.02 |

Error rate (non-2xx) was 0.00% in every run. In both breaker scenarios every response was partial, with the breaker on or off: the breaker does not bring the missing provider back.

What the numbers say:

- **Hedging** cuts p95 by about 63% for about 5% more downstream calls (4.00 to 4.19). p99 is not reliable: in some of the 5 runs it stayed near 600 ms, because with 4 providers about 1% of requests have a provider whose primary and hedge are both slow, which is right at the 99th percentile.
- **Coalescing** sends about 9 times fewer calls downstream (0.71 to 0.08). p95 also drops, since a request that joins a fetch in progress waits only for what is left of it.
- **The breaker against a hang** takes p50 from 817 to 67 ms. p99 stays above 800 ms: detecting the outage takes a timeout plus about ten failures, and each later probe is one slow request. A longer run would dilute that window and a shorter one would make it dominate.
- **The breaker against fast failures does not improve latency at all.** The p99 ranges overlap. Its only gain is not sending calls to a dead provider.

Reproduce with the following command (uses ports 8122 and 8123, takes about half an hour, overwrites `docs/benchmarks/` and the chart):

```
dotnet run -c Release --no-build --project tools/LoadGen -- bench
```

## Limitations

- Providers are synthetic. Each call draws its latency independently, which is the best case for hedging; real slowness is often correlated (one overloaded host, one expensive search). None of the numbers predict a real system.
- Everything ran on one machine over loopback, sharing CPU with the load generator. On Windows, timer resolution (about 15 ms) limits how precise small latencies and send times are.
- **Cold start is weak.** There is no warm-up, and the first search after startup took up to 1.6 s and returned 503 or a partial result. A 200 req/s burst 8 s after startup, with no earlier traffic, got only 21 successes out of 600, where the rate limit alone would have allowed about 250. A readiness warm-up and a per-provider concurrency limit are the first things to add.
- The budget is cooperative cancellation, not a hard guarantee. In exploratory runs (3 s warm-up, `localhost` provider URLs, unlike the published runs), a barely warm gateway hit by a stampede with coalescing off opened hundreds of connections, reported server-side durations of about 2 s against the 1 s budget, tripped its breakers and returned 503s. I have not isolated how much of that is Windows loopback, connection churn or thread-pool delay.
- No per-provider concurrency limit, which is the obvious next protection for the case above.
- Fixed hedge delay (next: derive it from each provider's observed p95). Count-based breaker window.
- No authentication; the rate limiter keys on the socket address, so it is wrong behind a proxy.

## Layout

```
src/FanoutGateway/     the gateway
  Quotes/              aggregation, cache, coalescing, paging
  Resilience/          breaker, hedge and retry, extra-load budget
  Telemetry/           instruments and live stats
src/FakeProviders/     synthetic suppliers with fault injection
tools/LoadGen/         open-loop load generator and benchmark
tests/                 unit and in-process end-to-end tests
deploy/                Prometheus and Grafana (untested)
docs/                  benchmark output and images
```

## License

MIT
