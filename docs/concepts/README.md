# Understanding the SimpleL7Proxy

The SimpleL7Proxy sits in front of your endpoints and manages the lifecycle of an AI request from arrival through execution, retry, and completion. The goal is to stay out of your way when things are calm and keep you online when they aren’t. At its simplest, the proxy can be configured as an simple LLM router: handling the authentication layer and retry logic while simultenously running thousands of requests. 

The proxy also includes toggleable features such as observability, user-profile enrichment and rules, priority-based queueing, token usage accounting and cost tracking, quota enforcement, model routing and substitution, LLM API response-format mapping, and asynchronous processing for long-running requests.

When traffic hits, the proxy checks credentials, drops junk requests, and lines up priority work before anything reaches an expensive model. The proxy then steps in to enforce your budget and rate rules—absorbing sudden spikes, blocking runaway usage, or failing over to another model if an upstream provider chokes. You get responses back immediately or via asynchronous notification if they are taking too long. You get full traces and exact token costs attached so you’re never guessing what happened or what it cost.

Under the hood, it keeps a constant pulse on backend health—failing over across regions when a region goes dark, and automatically shifting slow jobs to background processing so connections don't time out. Every routing choice, latency spike, and token spent gets logged for clean debugging and audit trails. And because it runs on Azure Container Apps, capacity scales up and down automatically with your traffic.

The included metrics server uses your model costs and tracks usage for every request, acting as the tokenomics gate.

<img alt="architecture" src="../assets/concepts/arch.png" />

---
## Quick Topics

<table>
<tr>
<td colspan="3" width="100%" valign="top">

### The User Profile

The user profile tells the proxy how to treat a caller’s requests.  It lets you assign the request usage tier, processing priority and other policies such as model selection, validation and async eligibility.  Unknown profile IDs can return 403, and API key or OAuth authentication can be required upfront.

For example, you can override the requested model for a pilot group of users while everyone else stays on the existing model—running a controlled rollout or A/B test without changing application code. Another example places a specific user into a Premium Tokenomics tier with a higher budget, or assign a high-volume team to a tier with higher token limits.

[See the FAQ →](../faq/user-profiles.md)

</td>
</tr>
<tr>
<td width="33%" valign="top">

### Token Budget and Quota

Token quotas and budgets control how much AI capacity a user or team can consume and spend.  The included metrics server acts as the gatekeeper for every request passing through the proxy and tracks token usage at an hour, day, and month level.  It also knows your own model costs and uses that information to throttle, block, delay, lower the priority or even switch the query to a cheaper model.

For example, a team that reaches its daily budget can be moved to a lower-cost model (gpt-6 → gpt-4o) while other teams continue unaffected.

The included three tiers: Standard, Privileged, and Premium are specified in the user profile and can have their individual limits and policy actions.

[Learn about Tokenomics →](tokenomics_scenario.md)

</td>
<td width="33%" valign="top">

### Priority Levels

While budgets control cost, priority levels allocate shared capacity according to business importance so less urgent traffic does not crowd out critical work.  You can control three areas:  

* **Queue order:** which requests get served first.
* **Capacity access:** which backends and PTU or PayGo resources a request can use.
* **Contention handling:** which requests are retried, delayed, or requeued when capacity is tight.

For example, prioritize critical requests (P1) on PTU capacity you already pay for, up to its throughput limit, and allow them to use PayGo when that capacity is full. Keep background work (P3) waiting for PTU capacity rather than generating additional PayGo charges.

This makes priority a way to protect critical workloads, maximize prepaid capacity, and control spillover costs.

[See the FAQ →](../faq/priority-levels.md)

</td>
<td width="33%" valign="top">

### Backend Selection & Failover

The proxy distributes requests across available endpoints and keeps traffic moving when an endpoint has problems.  It chooses an eligible backend based on routing rules, priority, load distribution, or latency and retries another eligible backend when a call encounters a retryable failure. Circuit breakers temporarily prevent calls to backends that are failing.

For example, try your primary region first, then use a backup region if the primary becomes unavailable — transparently.

The proxy knows which models can be routed to a host and can use either managed identity or key-based authentication to connect directly.  It also supports APIM connections as well as path-based or fallback routing (round-robin, random, probe latency, TTFB).

[See the FAQ →](../faq/apim-backend-routing.md)

</td>
</tr><tr>
<td colspan="3" width="100%" valign="top">

### Observability

Observability shows what happened to a request, why it happened, and where to investigate. Every processing stage emits structured events linked by a shared message ID, capturing backend attempts, retries, timing, token usage, and Tokenomics policy decisions separately from final outcomes. It lets you:

* **Troubleshoot requests:** Trace backend calls, retries, HTTP errors, and stage-by-stage timing.
* **Track usage and cost:** Capture input, cached-input, and output tokens from JSON and streaming responses.
* **Explain policy effects:** See when requests were throttled, delayed, or switched to another model.

For example, you can distinguish a slow backend from a budget policy delaying a request—so you fix the actual root cause.

Telemetry streams independently to Application Insights (Log Analytics), Event Hub, local JSON-lines files, or a custom sink. CompanionApp consumes Event Hub telemetry to power dashboards, alerts, and operational analysis across latency, errors, and spend.

[See the FAQ →](../faq/observability-telemetry.md)

</td></tr>
<tr>
<td width="33%" valign="top">

### Queueing & Fairness

The proxy improves user experience by letting users share capacity more fairly. Once incoming traffic exceeds your active worker count—for example, 3,000 concurrent requests across 1,000 workers leaves 2,000 queued—the proxy chooses which requests are processed first:

* **Favor important work:** Lower priority numbers sort first, followed by per-user secondary priority and enqueue time.
* **Keep workers busy:** Workers can prefer a priority level without locking it into a reserved pool, picking up other work when preferred queues are empty.
* **Balance shared tiers:** Users below their active-request share get a scheduling boost within their priority level—without jumping tiers or hitting hard concurrency caps.

* **Protect queue depth:** New ordinary requests return HTTP 429 once queue depth hits your admission threshold.

For example, if one team submits a large batch, a quieter user at the same priority level moves ahead of that batch rather than waiting behind every queued item. Because worker preferences can still pick up other priority levels, queue position shapes scheduling rather than guaranteeing exact execution order or wait time.

[See the FAQ →](../faq/queueing-fairness.md)

</td>

<td width="33%" valign="top">

### Long-Running Requests

Async handling decouples client wait time from backend execution time. An eligible request starts synchronously and becomes async if it exceeds an async timeout period:

* **Opt in selectively:** Requests that have async processing allowed in the user’s profile and requested by the client can become async.

* **Stay synchronous when fast:** If the request finishes quickly, the client gets the response normally.

* **Retrieve results when ready:** Get notified over Service Bus when processing finishes or check its status, then retrieve the result.

* **Secure blob access:** Each profile has a dedicated storage container containing only its own results.  

* **Secure notifications:** Each profile has a dedicated Service Bus topic that is used to notify them of processing status.

For example, an app can submit a lengthy LLM analysis, receive 202, and close its connection—letting a downstream consumer react to the Service Bus completion event and fetch the result from Blob Storage.

If callbacks are needed, a Logic App connected to the Service Bus is extremely effective.

[See the FAQ →](../faq/async-operation.md)

</td>
<td width="33%" valign="top">

### Performance & Resiliency with ACA

Guided by the Azure Well-Architected pillars for reliability and performance, resiliency is split between the application and the platform: the proxy handles request-level fault isolation and self-protection in code, while Azure Container Apps (ACA) manages replica lifecycle and horizontal scaling:

#### Proxy:

* **Shed excess load:** Admission checks delay or reject new requests when backend failures or resource backlogs make accepting more work unsafe.

* **Avoid failing backends:** Circuit breakers trip after successive failures (or Retry-After headers) and close again once the cooldown period passes.

* **Report replica health:** Health probes tell ACA whether each replica has initialized, is healthy, and is ready to receive traffic.

* **Drain gracefully on shutdown:** When ACA stops a replica, the proxy rejects new requests and finishes active and queued work within the shutdown window.

#### ACA:

* **Route and heal replicas:** ACA uses the proxy's health probes to route traffic only to ready replicas and recycle unhealthy ones.

* **Scale horizontally:** ACA scaling rules (such as HTTP concurrency or CPU targets) add or remove replicas to match demand.

For example, during a sudden traffic spike, the proxy's admission checks protect existing replicas from overload while ACA scales out new instances to absorb incoming traffic—leaving already-queued work to finish cleanly on its original replica.

[See the FAQ →](../faq/resilience-autoscaling.md)
</td>
</tr>
</table>

---

## You Should Now Be Able To

- [ ] Explain how a profile becomes a queue priority
- [ ] Explain how a profile can override the requested model
- [ ] Distinguish backpressure from circuit breaking
- [ ] Explain where priority-aware backend routing occurs
- [ ] Choose between direct and APIM backend modes
- [ ] Describe what changes and what stays local during autoscale and shutdown
- [ ] Decide when a request should use async processing
- [ ] Explain where telemetry goes and how to add a custom sink

---

## Related Documents

| Document | What it covers |
|----------|----------------|
| [User Profiles](../reference/user-profiles.md) | Per-user priority and async fields |
| [Load Balancing](../reference/load-balancing.md) | Native backend selection and retry |
| [Backend Hosts](../reference/backend-hosts.md) | Direct and probed host configuration |
| [Get It Running](../getting-started/README.md) | The next discovery path for running the proxy |

---
