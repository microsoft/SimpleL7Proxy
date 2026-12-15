# Check Backend Health

Check the proxy's health probes and diagnostic reports, identify backend health failures, and confirm that a model request succeeds.

## TL;DR

1. **Choose:** check the main proxy URL; check the sidecar separately only when one is deployed.
2. **Check:** call `/liveness`, `/startup`, and `/readiness`, then read `/health` and `/healthdetail` to investigate failures.
3. **Confirm:** check backend probe results and send a model request through the proxy; its response and `BackendHost` confirm forwarding.

## Which checks and settings matter?

**Use lifecycle probes for HTTP health status and diagnostic reports to investigate the cause.** The implemented detailed-report path is `/healthdetail` (singular); `/healthdetails` is not a diagnostic endpoint.

Units used in this doc: polling settings are milliseconds, sidecar timing is seconds, success thresholds are percentages, and queue limits are item counts.

| Check or setting | Default or response | Meaning and update behavior |
|---|---|---|
| Main proxy port: `Port` / `Cold:Server:Port` | `8000` | Main listener; changing the port requires a restart. Use the deployed HTTPS URL when accessing Azure ingress. |
| `GET /liveness` | HTTP `200`, body `OK` | Main listener can answer; does not test a backend. |
| `GET /startup` | HTTP `200` or `503` | Initialization gate plus the same current host, circuit/backpressure, event, and blob-queue checks as readiness. Can return `503` after startup. |
| `GET /readiness` | HTTP `200` or `503` | Aggregate traffic-readiness check, not a test of every model or backend credential. |
| `GET /health` | HTTP `200` diagnostic text when handled | Main-port overview with live startup/readiness states, workers, queues, services, and memory. Not a liveness alias. |
| `GET /healthdetail` | HTTP `200` diagnostic text when handled | Main-port expanded memory, GC, ThreadPool, component, and configured-host details. |
| `GET /forcegc` | Administrative action, not a health probe | Forces garbage collection and waits for pending finalizers. Do not use for routine monitoring. |
| `PollInterval` / `Cold:Server:PollInterval` | `15000` ms | Backend poll interval; first poll starts immediately. Restart required for changes. |
| `PollTimeout` / `Cold:Server:PollTimeout` | `3000` ms | Backend probe HTTP-client timeout. Restart required for changes. |
| `SuccessRate` / `Cold:CircuitBreaker:SuccessRate` | `80` percent | Minimum recorded probe success rate for the active host list. Restart required for changes. |
| `EVENTHUB_MAX_UNDRAINED_EVENTS` / `Cold:Server:MaxUndrainedEvents` | `10000` items | Readiness fails when undrained event count is greater than this limit. Restart required for changes. |
| `AsyncBlobMaxQueue` / `Cold:Async:Storage:MaxQueue` | `200` items | Readiness fails when blob queue depth is greater than this limit. Restart required for changes. |
| `HealthProbeSidecar` / `Warm:HealthProbe:Sidecar` | `Enabled=false;url=http://localhost:9000` | Optional status forwarding; warm App Configuration changes use sentinel refresh. Enabling it does not deploy the sidecar process. |
| Sidecar environment variable `HEALTHPROBE_PORT` | `9000` | Port for the separate .NET sidecar; restart the sidecar after changing it and match the proxy's sidecar URL. |
| Main status sampling / sidecar updates | `1` second / every `5` timer ticks | Main sampling begins after a `3`-second delay; sidecar pushes occur about every `5` seconds after sampling begins. Fixed in implementation. |
| .NET sidecar stale-update threshold | More than `20` seconds | GET lifecycle probes fail after a previously received update becomes stale. Fixed in implementation. |

> [!NOTE]
> Sidecar behavior here describes `src/HealthProbe`, the .NET implementation. A legacy Python sidecar has different stale-update behavior; see the [health endpoint reference](../reference/health-endpoints.md#2-sidecar-mode-high-performance) when operating that version.

## What do I need before checking?

**Use the URL of the proxy you configured, from a terminal with network access to it.** These examples use Bash and curl and can run from any working directory.

For a local proxy, set the URL below. For Azure, replace it with the HTTPS proxy URL from deployment output, not the backend URL or the App Configuration endpoint.

```bash
# Set the main proxy URL, without a trailing slash.
PROXY_URL="http://localhost:8000"
curl --silent --show-error --max-time 10 -i "$PROXY_URL/liveness"
```

The `10`-second curl timeout is a limit for these diagnostic commands, not the proxy's backend polling timeout. Use the exact endpoint paths without extra query parameters or trailing slashes.

> [!TIP]
> **Connection refused or timeout:** confirm the process is running, the port is published for a container, and ingress or network rules permit access. Inside a container, `localhost` refers to that container, not your computer.

## Is the proxy alive and ready?

**Check all three lifecycle endpoints before investigating a particular backend.** The main listener handles these checks immediately, outside the normal request queue.

```bash
curl --silent --show-error --max-time 10 -i "$PROXY_URL/liveness"
curl --silent --show-error --max-time 10 -i "$PROXY_URL/startup"
curl --silent --show-error --max-time 10 -i "$PROXY_URL/readiness"
```

- HTTP `200` with `OK` from `/liveness` means the main listener responds.
- HTTP `200` with `OK` from `/startup` and `/readiness` means their aggregate checks pass. The main probe handlers use a periodically sampled status.
- HTTP `503` with `Not Healthy.  Active Hosts: 0` can mean initialization is incomplete, there are no active hosts, event backlog exceeds its limit, or the blob queue exceeds its limit.
- HTTP `503` with `Not Healthy.  Failed Hosts: True` means circuit/backpressure status reports a failure or the event client is unhealthy.

Startup waits for `Backends`, `BackendTokens`, `Workers`, `UserProfiles`, and `EventClient`. Tokenomics adds its participant when enabled; asynchronous mode adds `AsyncTemplates`, `BlobWriter`, `SBQueue`, and `SBTopic`. Logs containing `[ GATE  ]` identify participants still pending; `[-READY-]` records completion of the initialization gate.

> [!TIP]
> **Liveness succeeds but readiness fails:** read the diagnostic reports next. A zero-host response is an aggregate failure label; adding another host does not resolve an event backlog or unfinished initialization.

## What do `/health` and `/healthdetail` tell me?

**Read the report body even when its HTTP status is `200`.** These are diagnostic reports, not orchestrator readiness checks, and they run through the worker queue.

```bash
# Read overview first, then expanded diagnostics on the main proxy port.
curl --silent --show-error --max-time 10 -i "$PROXY_URL/health"
curl --silent --show-error --max-time 10 -i "$PROXY_URL/healthdetail"
```

In `/health`, check:

- **Replica and AppConfig Status:** which replica answered, the selected configuration label, last refresh, and last sentinel value.
- **Hosts and `[OK]` / `[FAILED]`:** active host count and the circuit/backpressure flag. `[OK]` alone does not establish full readiness.
- **Probes:** the current `/startup` and `/readiness` evaluation. A body showing `503 ReadinessZeroHosts` or `503 ReadinessFailedHosts` identifies an unhealthy aggregate even though the report itself returned HTTP `200`.
- **Undrained / Blob Queue:** current counts beside their configured limits. Counts equal to the limits pass these checks; counts above them fail.
- **Workers and Queues:** worker count, worker-state counters, priority-queue state, and request-queue depth.
- **Services and Memory:** event-client type, queued items and flush activity, enabled async services, event-pool usage, and memory/GC statistics.

In `/healthdetail`, check:

- **Backend Hosts:** configured hosts, direct versus APIM mode, authentication summary, configured probe paths, and runtime call/error/latency summaries. `No Hosts` means no hosts are configured; it is different from zero active hosts.
- **Poller Interval:** effective backend polling interval.
- **Components:** worker states, request queue, event-client backlog and flush activity, blob initialization, and Service Bus statistics when configured.
- **ThreadPool & Process:** available/minimum/maximum worker and I/O threads, pending work, thread counts, timers, and handles.
- **Memory and GC:** managed/private/working-set memory, an estimated native allocation value, generation sizes, fragmentation, collections, and pause duration. Memory values labeled `MB` are calculated using 1024 × 1024 bytes.

The host `Status` call/error/average fields describe runtime traffic, not a per-host probe success percentage. Read poller events and backend status summaries for probe outcomes. `/healthdetail` does not repeat the overview's **Probes** block; use `/health` for that evaluation.

> [!WARNING]
> Diagnostic reports expose operational information, including backend addresses, authentication modes, configuration status, and storage connection information. Keep access restricted and review reports before sharing them.

The main proxy handles recognized health paths before its ordinary inbound request checks. Restrict access through ingress or network controls; upstream authentication can still apply. `/forcegc` is also handled as a special path, but it forces garbage collection and can pause request processing. Do not call it as part of health checks.

> [!TIP]
> **Lifecycle probes respond but reports time out:** inspect worker saturation and request queues. Keep orchestrator probes on lifecycle endpoints rather than queued diagnostic reports. **Wrong report path:** use `/healthdetail`, not `/healthdetails`.

## Is the proxy successfully probing the backend?

**Check the configured backend probe operation from the proxy's network environment, with the authentication the proxy uses.** This is a separate request from calling the proxy's own `/health`.

For an unauthenticated backend probe, enter its complete URL, including its configured path:

```bash
# Run from an environment with the same backend network access as the proxy.
read -r -p "Backend probe URL: " BACKEND_PROBE_URL
curl --silent --show-error --max-time 10 -i "$BACKEND_PROBE_URL"
```

The poller sends `GET` to the host's probe URL. It attaches a bearer token for OAuth/managed identity, or the configured API-key header and value for API-key authentication. Reproduce those requirements when testing manually; an unauthenticated curl request does not reproduce an authenticated probe.

Use [Connect APIM](connect-apim.md#configure-the-apim-host) for gateway subscription-key and managed-identity settings. A successful backend probe receives HTTP `2xx`; a login page or other unexpected body warrants checking that the URL is the intended probe operation.

For an APIM subscription-key probe, with `APIM_SUBSCRIPTION_KEY` already set securely in your shell:

```bash
# Send the gateway's required key without putting its literal value in the command.
curl --silent --show-error --max-time 10 -i "$BACKEND_PROBE_URL" \
    -H "Ocp-Apim-Subscription-Key: ${APIM_SUBSCRIPTION_KEY:?Set APIM_SUBSCRIPTION_KEY first}"
```

For managed identity, test from the environment using the proxy's identity and obtain a bearer token for the configured backend audience. A request using your developer identity tests that identity's access, not the deployed proxy's access. Avoid verbose curl traces when sending credentials.

Check the configured event destination and proxy logs:

- The `[POLLER ]` startup message reports the poll interval, threshold, and timeout.
- Poller events identify `Backend-Host`, `Port`, `Path`, `Code`, `Success`, and `Latency` for completed HTTP probes.
- A timed-out probe records `Code=Timeout` and its timeout value; network or URI errors use exception events.
- Backend status summaries identify hosts as **Active** or **Below threshold**, with success percentages and latency. They are emitted periodically from the poll loop, not on every probe; event visibility depends on the configured logging destinations.

For an Azure Container App, inspect console logs with Azure CLI:

```bash
read -r -p "Proxy resource group: " RESOURCE_GROUP
read -r -p "Proxy Container App name: " CONTAINER_APP
az containerapp logs show --resource-group "$RESOURCE_GROUP" --name "$CONTAINER_APP" --follow
```

Press **Ctrl+C** to stop following logs. Inspect each traffic-serving replica when results differ: a single ingress request or log stream does not cover every replica.

**Direct-mode hosts are not actively probed.** Hosts with an empty probe path or `/` are also treated as non-probeable. Their probe success rate is treated as 100%; use a model request to check actual connectivity and credentials.

For probeable hosts, failures before the first successful probe are ignored by the success-rate history, which reports 100% during that warmup. After the first success, the host retains up to 50 probe outcomes and stays active when the success rate meets or exceeds the configured threshold. A single failure does not always remove it; recovery also depends on the retained history.

> [!TIP]
> **Probe returns 401/403:** check the backend key/header, token audience, identity permissions, and gateway policy. **Probe returns 404:** check the host's probe path; it is not automatically the model request path. **Timeout or DNS/TLS error:** check resolution, network access, certificates, and service latency before changing polling settings.

## How do the checks fit together?

**Use each signal to answer a different question: listener, aggregate readiness, backend probe, then model forwarding.** This diagram is for developers identifying which check to run next.

```text
Your terminal
  |-- GET proxy /liveness ------------> Listener responds: 200 OK
  |-- GET proxy /startup, /readiness -> Aggregate allows traffic: 200 or 503
  |-- GET proxy /health, /healthdetail -> Diagnostic text: inspect body
  |
  `-- Model request through proxy ---> Selected backend ---> Expected response
                                           ^
Proxy poller -- GET configured probe -------| 2xx recorded for probeable hosts
                  Direct hosts skip this check
```

Worked example: a probeable host has completed warmup and has exactly two recorded successful probes, with the default 80% threshold. Assume the initialization gate is complete, the event client is healthy, and event/blob queues remain within their limits.

| Step | Recorded probe history | Active-host decision | Observable result and next action |
|---|---|---|---|
| 1. Normal operation | 2 successes / 2 probes = 100% | Host meets 80% threshold. | `/readiness` returns `200` when other aggregate checks pass. |
| 2. Probe fails | 2 successes / 3 probes ≈ 66.7% | Host falls below threshold. | If this is the only active host, readiness becomes `503` after status sampling. Inspect poller events for the failure. |
| 3. Fix the cause; next probe succeeds | 3 successes / 4 probes = 75% | Host remains below threshold. | Keep checking; one successful probe has not restored the required history. |
| 4. Following probe succeeds | 4 successes / 5 probes = 80% | Host meets threshold again. | Readiness returns to `200` after sampling if the other aggregate checks pass. |
| 5. Send a model request | Probe history alone is insufficient. | Request routing and backend authentication are exercised. | Expected model response and `BackendHost` confirm forwarding. |

> [!TIP]
> If observed readiness differs from this example, check the other configured hosts, initialization logs, circuit/backpressure state, event health, and queue limits. The example isolates probe-history behavior; it is not a fixed recovery-time guarantee.

## What if health probes use the sidecar?

**Check lifecycle status on the sidecar, but read diagnostic reports from the main proxy port.** The .NET sidecar serves cached status pushed by the proxy; it does not probe model backends itself.

Run these commands from the container environment where the sidecar listens. Replace the URL if its listening address or port differs.

```bash
SIDECAR_URL="http://localhost:9000"
for path in liveness startup readiness; do
    curl --silent --show-error --max-time 10 -i "$SIDECAR_URL/$path"
done
```

Before any status update, sidecar GET `/liveness` returns `200`, while startup and readiness begin in a zero-host state. After updates arrive, startup/readiness reflect the last pushed aggregate. If a previously received update becomes stale, GET `/liveness`, `/startup`, and `/readiness` all return `503` with the failed-hosts body.

Use **GET**, not `curl -I`: the .NET sidecar's HEAD handlers do not apply the stale-update check. `/health` and `/healthdetail` are not served by the sidecar and return `404`.

The proxy logs **External health probe sidecar enabled** when configured to push status. Failed pushes log **Probe server updated failed**; recovery logs **Probe server update succeeded**. Match the configured sidecar URL to the sidecar's listening port. `/internal/update-status` is the proxy-to-sidecar update channel, not a backend health test; do not overwrite its status manually.

> [!TIP]
> **Main readiness is healthy but sidecar GET probes fail:** inspect status-push failures and sidecar reachability before changing backend settings. Point orchestration probes at the intended process and use measured startup/response latency to set failure budgets; see [Troubleshoot Health Probes and Restarts](../troubleshooting/health-probes.md#configure-orchestrator-probes).

## How do I confirm the backend is usable?

**Finish with a model request through the proxy, not a health probe alone.** Use [CompanionApp Investigator](companionapp-investigator.md) or the [curl verification guide](verify.md#send-a-request), including any required inbound proxy credentials.

```bash
# Recheck traffic readiness before sending your model request.
curl --silent --show-error --max-time 10 -i "$PROXY_URL/readiness"
# Follow the linked request guide for your configured model and API.
```

- [ ] Main `/liveness` responds with HTTP `200`.
- [ ] Main `/startup` and `/readiness` return HTTP `200`.
- [ ] `/health` reports passing startup/readiness and queue counts within limits.
- [ ] For probeable hosts, recent poller events show successful probes; for direct hosts, the model request verifies access.
- [ ] If a sidecar is deployed, its GET probes agree after status propagation and updates remain current.
- [ ] A request through the proxy returns the expected model payload and its `BackendHost` identifies the selected backend.

> [!TIP]
> **Health passes but a model request fails:** check the model/API assignment, request path, provider credentials, and backend response. A probe operation can succeed independently of a model API.

You now know which layer is healthy and have a request-level check for the backend. For deeper diagnosis, use [backend troubleshooting](../troubleshooting/backend-hosts.md), [circuit-breaker troubleshooting](../troubleshooting/circuit-breaker.md), and [request details](companionapp-request-details.md).
