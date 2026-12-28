# Observability & Telemetry

SimpleL7Proxy exports structured operational metadata without forwarding arbitrary request or response text to its event sinks.

- **Every `ProxyEvent` export uses the same producer-side field allowlist**, including Application Insights, Event Hubs, file and custom event loggers.
- Only a validated bearer identifies the caller app. User aliases and reviewed feature labels are opt-in reporting fields.
- `ResponseModel` marks an estimate, not a request model. A fresh event does not prove that usage was measured, priced or enforced.

| Environment option | App Configuration (cold; restart required) | Default | Meaning |
|---|---|---|---|
| `EventModelLabels` | `Cold:Logging:EventModelLabels` | empty | Exact, comma-separated model labels approved for export; use only non-sensitive ASCII letters, digits, dot, underscore and hyphen, 1–64 characters, starting with a letter or digit. |
| `EventUserAliasKey` | `Cold:Logging:EventUserAliasKey` | empty | Secret: Base64 of 32 random bytes. Required for either alias source. The key alone emits nothing. |
| `EventUserAliasDelegated` | `Cold:Logging:EventUserAliasDelegated` | `false` | Alias the verified delegated caller's signed `oid`. |
| `EventEndUserAppIds` | `Cold:Logging:EventEndUserAppIds` | empty | Comma-separated, nonempty dashed application GUIDs allowed to assert an app-only `x-gw-end-user` pseudonym. |
| `EventFeatureLabels` | `Cold:Logging:EventFeatureLabels` | empty | Comma-separated, reviewed `app-guid/feature` pairs. Feature grammar: `^[a-z0-9][a-z0-9._-]{0,47}$`. |
| `EventItemKinds` | `Cold:Logging:EventItemKinds` | empty | Comma-separated, unique `app-guid/feature/kind` triples. Each pair must appear in `EventFeatureLabels`; kind grammar: `^[a-z][a-z0-9_-]{0,15}$`. |
| `ObserveRequestMetadata` | `Cold:Logging:ObserveRequestMetadata` | `false` | Observe request metadata when `TokenomicsEnable=false`. |
| `ObservePassThroughUsage` | `Cold:Logging:ObservePassThroughUsage` | `false` | Also observe usage in successful, unencoded JSON or SSE copied by the default pass-through processor. |
| `ObservePassThroughModel` | `Cold:Logging:ObservePassThroughModel` | `false` | During pass-through usage observation, allow a mapped response model if the request object has no `model` key. |
| `EventResponseModelMap` | `Cold:Logging:EventResponseModelMap` | empty | Comma-separated, exact `spelling=canonical` pairs. Both sides use `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`; targets must be in `EventModelLabels`. |
| `LocalEventDebug` | `Cold:Logging:LocalEventDebug` | `false` | Displays raw event details only in a non-redirected Development terminal (`DOTNET_ENVIRONMENT=Development`); does not change any exporter. |
| `EventBackendHostLabels` | `Cold:Logging:EventBackendHostLabels` | `false` | Exports per-host backend health rows labelled by the operator's host key; see [Monitor backend health](#monitor-backend-health-without-endpoints). |

Durations are milliseconds; token counts are nonnegative integers. The policy covers `ProxyEvent` producers, not independent SDK auto-collection, application `ILogger` messages, or trace files created by other components.

> [!NOTE]
> The per-request completion line and request error/warning `ILogger` messages from the proxy worker log only the request GUID, the projected `MID`, the validated route label, an allowlisted model and the exception or proxy-error type. They omit URLs, paths, user IDs and exception text. Other `ILogger` messages are not covered by this projection.

## Telemetry Channels
Data is emitted to the following configured sinks:
1.  **Azure Application Insights**: (Recommended for Production) Set `APPINSIGHTS_CONNECTIONSTRING`. Handles structured telemetry (requests, dependencies, exceptions) directly via `TelemetryClient`.
2.  **Azure Event Hubs**: High-volume streaming ingestion. Include `eventhub` in `EVENT_LOGGERS` and set `EVENTHUB_CONNECTIONSTRING` (or `EVENTHUB_NAMESPACE` for managed identity).
3.  **Local Log File**: JSON event log for debugging/testing. Include `file` in `EVENT_LOGGERS` and optionally set `LOGFILE_NAME`.
4.  **Console/Stdout**: For container logging and local debugging.

---

## Event Logging Architecture

Every proxied request produces a `ProxyEvent` — a key/value dictionary containing request metadata, timing, token usage, and other dimensions. These events are serialized to JSON and dispatched to one or more **event logger backends** via the `CompositeEventClient` fan-out.

### How It Works

```
Verified app + reviewed attribution (item only on the final root request) + request method + final observation
    ↓
ProxyEvent.SendEvent() → allowlisted metadata
    ├── Application Insights request/dependency/exception/event
    └── CompositeEventClient.SendData(projected JSON)
            ├── LogFileEventClient.SendData(json)   ← if "file" enabled
            ├── EventHubClient.SendData(json)        ← if "eventhub" enabled
            └── CustomLogger.SendData(json)          ← if custom type enabled
```

1. `ProxyEvent` collects per-request data (status, duration, tokens, headers, etc.).
2. The producer selects typed fields and the compiled version. Arbitrary dictionary and common-header fields do not cross this boundary. Engine policy decisions and request outcomes use the actual HTTP method, just like observe mode.
3. The event is serialized and passed to `CompositeEventClient.SendData()`.
4. `CompositeEventClient` iterates a `FrozenDictionary` snapshot of registered backends — zero-lock, zero-allocation on the hot path.
5. Each backend buffers events in a `ConcurrentQueue` and flushes them asynchronously on a background loop.

### Configuration Reference

| Environment Variable | Default | Description |
| :--- | :--- | :--- |
| `EVENT_LOGGERS` | `file` | Comma-separated list of backends to enable: `file`, `eventhub`, or a fully-qualified type name. |
| `LOGFILE_NAME` | `eventslog.json` | Output path for the local file logger. |
| `LOGTOFILE` | `false` | **(Legacy)** When `EVENT_LOGGERS` is not set, `true` → `file`, `false` → `eventhub`. |
| `EVENTHUB_CONNECTIONSTRING` | — | Connection string for Azure Event Hubs. |
| `EVENTHUB_NAMESPACE` | — | Event Hub namespace for managed-identity auth (alternative to connection string). |
| `EVENTHUB_NAME` | — | The specific Event Hub name to write to. |
| `EVENT_HEADERS` | `SimpleL7Proxy.Events.CommonEventHeaders` | In-process default fields; cannot expand the export allowlist. |

### Built-in Backends

**Use File for local inspection and Event Hub for streaming JSON events to downstream consumers.** Both can be enabled together; neither requires replacing the other or disabling Application Insights.

**Local Log File** (`file`)
- Writes JSON lines to disk via `LogFileEventClient`.
- Buffers events and flushes them in batches.
- Suitable for local debugging and testing.
- `LogFileName` sets the output path inside the proxy process or container; it does not select the file sink. Select `file` in `EventLoggers` and use a persistent mount when logs must survive container replacement.

```text
EventLoggers=file,eventhub
LogFileName=/logs/proxy-events.json
EventHubName=proxy-events
```

> [!NOTE]
> **`LogToFile` is a legacy fallback, not an additional destination switch.** It is consulted only when `EventLoggers` is unset: true selects File and false selects Event Hub. An explicit `EventLoggers` value takes precedence; `none` disables event sinks, not the independently configured Application Insights channel.

**Azure Event Hubs** (`eventhub`)
- Streams events to Azure Event Hubs via `EventHubClient`.
- Supports connection-string auth or managed-identity auth (`EVENTHUB_NAMESPACE`).
- Use it when another service needs to consume a high-volume event stream. The sink transports JSON events, including request metrics; downstream storage, dashboards, or alerts are the consumer's responsibility.
- Batches events using the Event Hubs SDK `EventDataBatch` for throughput.
- If the Event Hub connection fails at startup, the backend is silently disabled and other backends continue.

Both backends are **sibling sinks** managed by `CompositeEventClient` — they can run simultaneously. Set `EVENT_LOGGERS=file,eventhub` to enable both. Each backend self-registers on successful startup; if one fails (e.g., EventHub timeout), the others continue unaffected.

> [!TIP]
> **No file output?** Check that File is selected and its path is writable. **No Event Hub output?** Check the hub name, authentication configuration, and logger startup status; selecting a destination does not provide its credentials.

---

<details>
<summary>Custom Event Loggers</summary>

Besides the built-in `file` and `eventhub` backends, you can create your own event logger by implementing `IEventClient` and `IHostedService` in the `SimpleL7Proxy` assembly.

### Steps

1. Create a class that implements both `IEventClient` and `IHostedService`.
2. Accept `CompositeEventClient` (and any other DI services) in the constructor.
3. In `StartAsync`, perform setup and call `_composite.Add(this)` to register with the fan-out.
4. In `SendData`, process or forward the JSON event string.
5. Reference the class by its **fully-qualified type name** in `EVENT_LOGGERS`.

### Example

```csharp
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SimpleL7Proxy.Events;

public class ConsoleEventLogger : IEventClient, IHostedService
{
    private readonly CompositeEventClient _composite;
    private readonly ILogger<ConsoleEventLogger> _logger;

    public ConsoleEventLogger(CompositeEventClient composite, ILogger<ConsoleEventLogger> logger)
    {
        _composite = composite;
        _logger = logger;
    }

    public int Count => 0;
    public string ClientType => "Console";
    public Task StopTimerAsync() => Task.CompletedTask;

    public void SendData(string? value)
    {
        if (!string.IsNullOrEmpty(value))
            _logger.LogInformation("[EVENT] {Value}", value);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _composite.Add(this);
        _logger.LogInformation("[SERVICE] ✓ ConsoleEventLogger started");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => StopTimerAsync();
}
```

**Usage:**
```
EVENT_LOGGERS=file,SimpleL7Proxy.Events.ConsoleEventLogger
```

The proxy uses `ActivatorUtilities.CreateInstance` to construct custom loggers, so all constructor dependencies are resolved from DI automatically. If instantiation fails, the error is logged and the remaining loggers continue.

> **Security:** Only types within the `SimpleL7Proxy` assembly are resolved. External assemblies cannot be loaded via `EVENT_LOGGERS`.

</details>

---

<details>
<summary>Custom Event Headers</summary>

`ICommonEventData` supplies in-process default fields. It is not a way to export extra dimensions: only the compiled `Ver` is included in projected events. Container/replica names and custom defaults are omitted.

### Default Behaviour

The built-in `CommonEventHeaders` class produces:

| Field | Source |
| :--- | :--- |
| `Ver` | `Constants.VERSION` (build-time) |
| `Replica` | `ProxyConfig.ReplicaName` (not exported) |
| `ContainerApp` | `ProxyConfig.ContainerApp` (not exported) |

### Creating a Custom Implementation

1. Create a class that implements `ICommonEventData`.
2. Accept `IOptions<BackendOptions>` in the constructor.
3. Return a `FrozenDictionary<string, string>` from `DefaultEventData()`.
4. Set `EVENT_HEADERS` to the fully-qualified type name.

```csharp
using System.Collections.Frozen;
using Microsoft.Extensions.Options;
using SimpleL7Proxy.Config;

namespace SimpleL7Proxy.Events;

public class MyCustomEventHeaders : ICommonEventData
{
    private readonly FrozenDictionary<string, string> _data;

    public MyCustomEventHeaders(IOptions<BackendOptions> options)
    {
        var bo = options.Value;
        _data = new Dictionary<string, string>
        {
            ["Ver"] = Constants.VERSION,
            ["Revision"] = bo.Revision,
            ["ContainerApp"] = bo.ContainerApp,
            ["Region"] = Environment.GetEnvironmentVariable("AZURE_REGION") ?? "unknown",
            ["Tenant"] = Environment.GetEnvironmentVariable("TENANT_ID") ?? "default"
        }.ToFrozenDictionary();
    }

    public FrozenDictionary<string, string> DefaultEventData() => _data;
}
```

**Usage:**
```
EVENT_HEADERS=SimpleL7Proxy.Events.MyCustomEventHeaders
```

### Fallback Behaviour

If the configured `EVENT_HEADERS` type cannot be found, does not implement `ICommonEventData`, or throws during construction, the proxy logs a warning and falls back to `CommonEventHeaders` automatically. The proxy will always start successfully regardless of event header misconfiguration.

</details>

## AI Token Metrics (Streaming)
Standard gateways cannot count tokens in streaming responses (Server-Sent Events/SSE) because the "usage" field is often only sent in the final chunk, or requires aggregating chunks.

SimpleL7Proxy uses a specialized **Stream Processor** to parse response bodies on-the-fly without buffering the full response (which would add latency).

### Extracted Metrics
For requests routed to a host with `processor=OpenAI` configured, the following metrics are automatically extracted and logged:

| Metric Field | Description |
| :--- | :--- |
| **`Usage.Prompt_Tokens`** | Number of tokens in the input prompt. |
| **`Usage.Completion_Tokens`** | Number of tokens generated in the response. |
| **`Usage.Total_Tokens`** | Total billable tokens for the request. |

### Log Schema
These metrics appear in the **Custom Dimensions** of the `Request` or `Event` telemetry in Application Insights.

**Kusto Query Example (App Insights):**
```kusto
requests
| where customDimensions contains "Usage.Total_Tokens"
| project
    timestamp,
    Duration = duration,
    TotalTokens = toint(customDimensions["Usage.Total_Tokens"]),
    PromptTokens = toint(customDimensions["Usage.Prompt_Tokens"]),
    Model = customDimensions["Model"]
| summarize avg(TotalTokens) by bin(timestamp, 1h)
```

## Attribute calls without changing policy

**Group `UserAlias` and `CallerFeature` by the same record's `ValidatedCallerAppId`.** The proxy reads the two assertion headers after header removal and before profile enrichment. Neither field changes `UserID`, priority, workload, quotas, grants, routing or settlement.

```text
EventUserAliasDelegated=true
EventEndUserAppIds=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa
EventFeatureLabels=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/reports.v1
```

Supply `EventUserAliasKey` separately by secret reference. `UserAlias` is a 64-character lowercase hex HMAC-SHA256 over ASCII input. GUIDs in the HMAC use 32 lowercase hex digits without hyphens.

- Delegated: a valid, nonempty `scp` and a signed, nonempty `oid` select `s7p-user-v1:{app}:{oid}`. The header is never a fallback.
- App-only: no `scp` and a listed app select `s7p-end-user-v1:{app}:{pseudonym}`. Trim `x-gw-end-user` and require `^[A-Za-z0-9_-]{22,128}$`, excluding dashed and 32-hex GUIDs. Even a 64-hex input is hashed again.
- If present, `idtyp` must agree (`user` or `app`, respectively). Malformed or conflicting claims suppress the alias. The raw assertion headers are not exported or assigned to Application Insights user/session fields.
- `CallerFeature` is the bare, trimmed `x-gw-feature` only for an exact reviewed pair. An invalid or unlisted assertion omits that field, not the call.

> [!WARNING]
> **Upgrading from key-only configuration:** select the intended alias source explicitly. A missing or invalid required key prevents startup. Rotating the key renumbers every alias.

## Link a request to the original item

**Enable item export only for an app that creates random, non-secret 16-byte item references and replaces client-supplied assertions.** The proxy can verify the app and the format, not how the app generated the reference. Never use a session ID, credential, user ID, name or URL.

```text
EventFeatureLabels=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/read
EventItemKinds=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/read/book
StripRequestHeaders=x-gw-session
```

The third line keeps the header off the backend request; add it to any existing strip list. `DisallowedHeaders` removes the header **before** attribution instead.

| Step | Example | Result |
|---|---|---|
| 1. The listed app presents an app-only bearer with `x-gw-feature: read`. | `x-gw-session: book.0123456789abcdef0123456789abcdef` | One exact kind, a dot and 32 lowercase hex digits qualify. |
| 2. The final `S7P-ProxyRequest` has `ParentId` equal to its projected `MID`. | Same `ValidatedCallerAppId` and `CallerFeature` | `CallerItemKind=book` and `CallerItemHandle=0123456789abcdef0123456789abcdef` are exported together. No alias key is required. |
| 3. An operator opens the request in Companion. | [Configure the matching route](../../src/CompanionApp/readme.md#original-item-links) | **Open original** uses only that route and the handle. The destination must authorize the viewer again. |

> [!TIP]
> **No item fields?** Check the caller, feature, kind, header count and root event. Delegated calls, attempts, summaries, child requests and malformed assertions never supply an item. Invalid or duplicate configuration prevents startup.

## Interpret response-derived model estimates

**Keep estimates separate from request-model coverage and priced spend.** With Tokenomics off and both observation prerequisites enabled, configure these settings together:

```text
EventModelLabels=example-model
ObservePassThroughModel=true
EventResponseModelMap=example-v2=example-model,example-model=example-model
```

Only a complete JSON request object without a top-level `model` qualifies. An unlisted, empty, non-string or duplicate model blocks fallback. So do ambiguous top-level names, more than 128 keys or a name longer than 128 encoded bytes. Nested content never supplies a model.

The observer waits for the copy to finish. It reads JSON root `model`, Chat final usage `model` before `[DONE]`, Responses `response.completed`'s `response.model`, or Messages `message_start`'s `message.model` confirmed by final `message_delta` usage. A conflict, failed envelope or truncated copy suppresses the estimate.

| Worked example | Result |
|---|---|
| 1. A POST contains `{"input":[]}`; the response names `example-v2` with 11 input and 4 output tokens. | The proxy observes 11 and 4 independently of model mapping. |
| 2. The response completes successfully and the spelling matches the map above. | `S7P-ProxyRequest` and the observe-mode `S7P-Tokenomics` `RequestOutcome` carry `ResponseModel=example-model`, not `Model`, `EffectiveModel` or `Cost`. |
| 3. A second call returns `Example-v2` instead. | Counts remain available, but the case mismatch leaves the estimate unknown, not $0. |

> [!TIP]
> **No estimate?** Check the processor, observation switches and exact mapping. Empty maps and unmapped spellings emit nothing. Use explicit self-pairs; no implicit match, wildcard, case folding or chaining. Malformed entries, duplicate sources and unlisted targets prevent startup.

## Interpret a request or retry

**Join records by their opaque correlation IDs, not by a URL or user name.** Valid GUIDs and proxy-generated request/attempt IDs become 32 hex characters; malformed IDs are omitted. `MatchedRoute` comes from a configured route or selected host key, never from the raw path. Do not put sensitive data in operator-defined route or model names.

```text
Status=429
Attempts=2
ErrorClass=Throttled
```

| Worked example | Export | Meaning |
|---|---|---|
| A verified caller sends a request with a query and a user agent | `ValidatedCallerAppId`, no URL or user agent | The caller application, not an incoming identity header, was authenticated. |
| A second backend attempt returns HTTP 429 after 42 ms | `Attempts=2`, `Status=429`, `Duration=42`, `ErrorClass=Throttled` | Investigate throttling without collecting the backend error text. |
| A Tokenomics outcome reports unavailable usage | `UsageAvailable=false`, no canonical token counts | Timing/status can be current while financial reporting is incomplete. |

> [!NOTE]
> A connected Companion reader does not establish freshness. Check the latest valid summary timestamp, outcome count and `UsageAvailable` coverage. Missing usage is not zero usage, and event delivery does not enforce a budget.

## Monitor backend health without endpoints

**`S7P-Backend` events export per-host rows only when `EventBackendHostLabels=true`, and each row is named by a label, never by its URL.** When the option is off, the event carries only `ActiveHostsCount`, as before.

```text
EventBackendHostLabels=true
Host1=https://primary.example.test
Host-secondary=https://secondary.example.test
```

| Exported field | Value |
|---|---|
| `{n}-Host` | The host key (`Host1`, `Host-secondary`) when it is a 1–64 character label of ASCII letters, digits, `.`, `_` or `-`, starting with a letter or digit, and contains neither the configured DNS host nor the IP; otherwise `host-<ordinal>` (1-based position in the configured host list). |
| `{n}-Status` | `Active` or `BelowThreshold` |
| `{n}-Latency` | Non-negative milliseconds (decimal) |
| `{n}-SuccessRate` | Percentage, 0–100 (decimal) |
| `{n}-Calls`, `{n}-Errors` | Non-negative integers |
| `LoadBalanceMode` | `latency`, `timetofirstbyte`, `roundrobin`, `prioritygroup` or `random` |
| `SuccessRate` | Healthy threshold as a fraction, 0–1 (decimal) |

`{n}` is the row number in latency order, so a host's row number can change between events; join on `{n}-Host`. Rows without a valid label are not exported.

> [!TIP]
> **Seeing `host-2` instead of a name?** The key was rejected, for example because it repeats the endpoint's host name. The proxy logs one warning per host with the ordinal only; rename the key, such as `Host-secondary`, and restart.

## Debug locally

**Header capture and request debug flags cannot widen the exported schema.** For local diagnosis only, start the proxy in an interactive terminal:

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
$env:LocalEventDebug = 'true'
dotnet run --project src/SimpleL7Proxy
```

> [!WARNING]
> The terminal may display sensitive raw event data. Do not record or share it. A redirected stdout/stderr keeps the metadata-only view; Event Hubs, Application Insights, file and custom event sinks never opt out.
