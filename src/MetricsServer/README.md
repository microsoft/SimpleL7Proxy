# MetricsServer

In-memory rollup metrics server for SimpleL7Proxy services. Other services POST rollup counters; operators and services query rolled up status per user and per model.

**TL;DR**
- Run it: `dotnet run --project src/MetricsServer` (listens on loopback port 9100 only).
- Send rollups: `POST /metrics/rollup` with one record, a JSON array, or `{"records":[...]}`.
- Query status: `GET /metrics/status?user=alice&model=gpt-4o&window=300`.

> [!IMPORTANT]
> Data is kept in memory only. Nothing is persisted, and all counters are lost on restart.

> [!WARNING]
> **The server has no authentication, so it accepts connections on loopback only (`127.0.0.1` and `::1`).** Run it in the same network namespace as its callers, for example as a sidecar of the proxy. Ingress, published container ports, and probes sent to the container or pod IP cannot reach it.

## Units used in this doc

Durations are seconds unless the name ends in `Ms` (milliseconds). Timestamps are Unix seconds (UTC).

## Configuration

| Environment variable | Default | Units | Description |
| --- | --- | --- | --- |
| `METRICSSERVER_PORT` | `9100` | port | TCP port Kestrel listens on, on the loopback interfaces only. |
| `METRICSSERVER_BUCKET_SECONDS` | `60` | seconds | Width of one rollup bucket. |
| `METRICSSERVER_BUCKET_COUNT` | `60` | buckets | Buckets retained per user/model series. |
| `METRICSSERVER_MAX_SERIES` | `100000` | series | Cap on distinct user/model pairs held in memory. |
| `METRICSSERVER_MAX_BODY_BYTES` | `4194304` | bytes | Maximum accepted request body size. |
| `APPINSIGHTS_CONNECTIONSTRING` | empty | string | Application Insights connection string. Telemetry is off when empty. `APPLICATIONINSIGHTS_CONNECTION_STRING` is accepted as a fallback. |
| `METRICSSERVER_TELEMETRY_INTERVAL_SECONDS` | `60` | seconds | How often server counters are published to Application Insights. |
| `AppConfigurationEndpoint` | empty | HTTPS URL | Azure App Configuration endpoint. Polling is disabled when unset or blank. |
| `AppConfigurationLabel` | empty | string | Exact label to fetch; empty, `\0`, or a null character selects settings without a label. |

Retention window = `METRICSSERVER_BUCKET_SECONDS` × `METRICSSERVER_BUCKET_COUNT` (default 1 hour). Values that are missing, unparsable, or out of range fall back to the default. All settings are read once at startup.

### Fetching App Configuration settings

**When an endpoint is configured, the server fetches all keys for the selected label at startup and every 15 minutes.**

```bash
export AppConfigurationEndpoint=https://your-store.azconfig.io
export AppConfigurationLabel=production
dotnet run --project src/MetricsServer
```

Authentication uses one shared `DefaultAzureCredential` and `ConfigurationClient`. Grant the service identity **App Configuration Data Reader** access to the store. For local development, sign in with an identity that has the same access.

The standalone `AppConfigurationReader` hosted service owns polling and caching independently of `MetricsHttpServer`. Successful downloads atomically replace its in-memory `AppConfigurationSettings` snapshot, including removing deleted keys. The same reader instance is available through dependency injection.

The cached settings do not change startup options. Tokenomics lookup budgets use the latest parsed model pricing. HTTP serving continues while downloads run, and shutdown cancels outstanding requests.

**`Warm:Tokenomics:Options` is parsed with the existing `TokenomicsSettings.TryParse` parser after each successful download.** The last valid typed value is available through `AppConfigurationReader.TokenomicsSettings`; parser defaults apply before the first valid value. Missing keys retain the last valid typed settings.

> [!TIP]
> After each successful parse, the reader logs one `Tokenomics model cost per token` line per model with its `Input`, `CachedInput`, and `Output` prices, or `no models configured` when `ModelCostPerToken` is empty.

> [!WARNING]
> If parsing fails, the reader retains the last valid typed settings and logs the offending string. Correct the value in App Configuration using the parser's comma- or semicolon-separated `key=value` format; the next successful refresh retries parsing.

> [!NOTE]
> A failed download retains the last successful snapshot (empty until the first success) and is retried on the next 15-minute tick. Check the `App Configuration refreshed` log for the fetched key count.

> [!WARNING]
> If refresh fails, check endpoint connectivity, the selected label, and the credential's data-plane role. Only invalid `Warm:Tokenomics:Options` values are logged; do not put secrets in that setting.

## Endpoints

| Method | Path | Purpose |
| --- | --- | --- |
| `POST` | `/metrics/rollup` | Merge rollup records into the store. |
| `GET` | `/metrics/status` | Aggregated status for a user, a model, or both. |
| `GET` | `/metrics/series` | Bucketed time series for the same filters. |
| `GET` | `/metrics/users` | Known users, optionally filtered by `model`. |
| `GET` | `/metrics/models` | Known models, optionally filtered by `user`. |
| `GET` | `/metrics/stats` | Server counters and memory footprint. |
| `POST` | `/tokenomics/metrics/rollups` | Registered tokenomics rollup route; returns `501 Not Implemented`. |
| `POST` | `/tokenomics/metrics/outcomes` | Registered tokenomics outcome route; returns `501 Not Implemented`. |
| `POST` | `/tokenomics/metrics/model-throttles` | Registered model-throttle route; returns `501 Not Implemented`. |
| `GET` | `/tokenomics/metrics/lookup?u={userId}&m={model}` | Current tokenomics data for one user/model combination. |
| `GET`/`HEAD` | `/health`, `/liveness`, `/readiness` | Container probes. |

Query parameters for `/metrics/status` and `/metrics/series`: `user`, `model`, and `window` (seconds). Omit `user` or `model` to aggregate across all values. `window` defaults to, and is capped at, the retention window, and is rounded up to whole buckets.

The tokenomics lookup requires both `u` (user identifier) and `m` (model identifier).

The response includes `HourlyUserBudget`, `DailyUserBudget`, `MonthlyUserBudget`, `HourlyModelBudget`, `DailyModelBudget`, and `MonthlyModelBudget`, expressed as consumed USD rather than remaining limits. User budgets cover the requested user/model pair; model budgets cover that model across all users.

Daily/monthly budgets use existing token totals: `(InputTokens - CachedTokens) × Input + CachedTokens × CachedInput + OutputTokens × Output`, with non-cached input clamped to zero. Prices come from `Warm:Tokenomics:Options` for the requested model (case-insensitive); missing model pricing or totals return `0`.

> [!NOTE]
> Hourly token counts, detection flags, 429 counts, average latency, and budgets are present but remain `0`/`false`. No hourly aggregation is implemented.

## Sending rollups

**Rollup counters are additive; the server never stores individual requests.**

```bash
curl -X POST http://localhost:9100/metrics/rollup \
  -H 'Content-Type: application/json' \
  -d '{"user":"alice","model":"gpt-4o","requests":10,"successes":9,"failures":1,"latencyMsTotal":4200,"latencyMsMax":900,"promptTokens":1200,"completionTokens":800}'
```

Accepted payload shapes: a single object, a JSON array of objects, or `{"records":[ ... ]}`.

Record fields: `user`, `model`, `requests`, `successes`, `failures`, `latencyMsTotal`, `latencyMsMax`, `promptTokens`, `completionTokens`, `timestamp`.

- `user` and `model` are trimmed, matched case-insensitively, and recorded as `unknown` when empty.
- `requests` defaults to `successes + failures` when omitted or zero.
- `timestamp` defaults to now. Records older than the retention window, or more than one bucket in the future, are rejected.

The response body is `{"accepted":N,"rejected":M}`. Status codes:

- `202 Accepted` — at least one record was merged.
- `503 Service Unavailable` — nothing merged because the series limit was reached; retrying later can succeed.
- `400 Bad Request` — nothing merged because every record was unusable or outside the retention window, or the body was empty or not valid JSON.
- `413 Payload Too Large` — the body exceeded `METRICSSERVER_MAX_BODY_BYTES`.

## Querying status

```bash
curl 'http://localhost:9100/metrics/status?user=alice&model=gpt-4o&window=300'
```

```json
{
  "user": "alice", "model": "gpt-4o",
  "windowSeconds": 300, "windowStart": 1758484800, "windowEnd": 1758485100,
  "seriesCount": 1, "requests": 10, "successes": 9, "failures": 1,
  "successRate": 0.9, "averageLatencyMs": 420, "maxLatencyMs": 900,
  "promptTokens": 1200, "completionTokens": 800,
  "lastUpdate": 1758485090, "status": "healthy"
}
```

`status` is derived from the failure ratio in the window: `unknown` with no requests, `healthy` at or below 5% failures, `degraded` at or below 25%, `unhealthy` above that.

> [!TIP]
> Query `?user=alice` alone for a per-user rollup across every model, or `?model=gpt-4o` alone for a per-model rollup across every user.

## Memory model

Each user/model pair owns a fixed ring of buckets, so memory per series is constant and total memory is bounded by `METRICSSERVER_MAX_SERIES`. Counters are updated with interlocked operations, so concurrent ingest calls do not block each other. A background loop removes series that have received nothing for a full retention window.

## Application Insights

**Telemetry is enabled only when a connection string is configured.** Set `APPINSIGHTS_CONNECTIONSTRING` (or `APPLICATIONINSIGHTS_CONNECTION_STRING`) to register the Application Insights SDK (`Microsoft.ApplicationInsights.WorkerService`, .NET 10). When it is set the service:

- Sends all `ILogger` output to Application Insights in addition to the console.
- Stamps every item with cloud role `metricsserver`, the machine name as role instance, and the version from `Constants.cs`.
- Publishes `MetricsServer.SeriesCount`, `MetricsServer.UserCount`, `MetricsServer.ModelCount`, `MetricsServer.RecordsIngested`, and `MetricsServer.RecordsDropped` custom metrics on the telemetry interval.

Adaptive sampling is disabled so counter values are not distorted.

```bash
export APPINSIGHTS_CONNECTIONSTRING="InstrumentationKey=...;IngestionEndpoint=https://...;"
dotnet run --project src/MetricsServer
```

## Running in a container

```bash
cd src
docker build -f MetricsServer/Dockerfile -t metricsserver:v1.0.0 .
# Join the caller's network namespace; a published port (-p) cannot reach a loopback listener.
docker run --network container:<proxy-container> metricsserver:v1.0.0
```

`build.sh` builds the image, tags it with the version from `Constants.cs`, and pushes it to ACR. Set `ACR` (and optionally `ACRGROUP`) first, or let the script source `deployment/proxy-with-sidecar/deploy.parameters.sh`:

```bash
export ACR=myregistry
./build.sh
```

## Troubleshooting

| Symptom | Cause | Check |
| --- | --- | --- |
| `503` from `/metrics/rollup` | Series limit reached | `GET /metrics/stats` for `seriesCount` vs `maxSeries` and `recordsDropped` |
| `400` from `/metrics/rollup` with `rejected > 0` | Timestamps outside retention, or null/unusable records | Compare record `timestamp` values against `retentionSeconds` in `/metrics/stats` |
| `status` stays `unknown` | No requests matched the window | Widen `window`, or confirm the `user`/`model` spelling with `/metrics/users` and `/metrics/models` |
| Counters reset unexpectedly | Process restarted | Data is in memory only; check container restarts |
| `400 Invalid JSON payload` | Malformed body | Validate the JSON and `Content-Type: application/json` |
| Connection refused from another container, host, ingress, or probe | The server listens on loopback only | Run it in the caller's network namespace and call `http://127.0.0.1:9100` |
