# Understanding the SimpleL7Proxy

The SimpleL7Proxy sits in front of your endpoints and manages the lifecycle of an AI request from arrival through execution, retry, and completion. The goal is to stay out of your way when things are calm and keep you online when they aren’t. At its simplest, the proxy can be configured as an simple LLM router: handling the authentication layer and retry logic while simultenously running thousands of requests. 

The proxy also includes toggleable features such as observability, user-profile enrichment and rules, priority-based queueing, token usage accounting and cost tracking, quota enforcement, model routing and substitution, LLM API response-format mapping, and asynchronous processing for long-running requests.

When traffic hits, the proxy checks credentials, drops junk requests, and lines up priority work before anything reaches an expensive model. The proxy then steps in to enforce your budget and rate rules—absorbing sudden spikes, blocking runaway usage, or failing over to another model if an upstream provider chokes. You get responses back immediately or via asynchronous notification if they are taking too long. You get full traces and exact token costs attached so you’re never guessing what happened or what it cost.

Under the hood, it keeps a constant pulse on backend health—failing over across regions when a region goes dark, and automatically shifting slow jobs to background processing so connections don't time out. Every routing choice, latency spike, and token spent gets logged for clean debugging and audit trails. And because it runs on Azure Container Apps, capacity scales up and down automatically with your traffic.


<img width="1308" height="534" alt="image" src="../assets/concepts/arch.png" />

---
## Quick Topics

<table>
<tr>
<td colspan="3" width="100%" valign="top">

### The User Profile

When user profiles are enabled, the proxy uses the caller's profile to set the request's priority level and Tokenomics tier (Standard, Privileged, or Premium) before queueing. Shared or inline rules can also shape model selection, validation, downstream APIM policies, and async eligibility. Unknown profile IDs can return 403, and API key or OAuth authentication can be required upfront.

For example, you can override the requested model for a pilot group of users while everyone else stays on the existing model—running a controlled rollout or A/B test without changing application code. Another example places specific user into a Premium Tokenomics tier with a higher budget, or assign a high-volume team to a tier with higher token limits.

[See the FAQ →](../faq/user-profiles.md)

</td>
</tr>
<tr>
<td width="33%" valign="top">

### Token budget and quota

Every request passing through the proxy is checked against token quotas and USD budgets across input, cached-input, and output tokens. You can set hourly, daily, and monthly limits—and choose what happens when a limit is hit—for Standard, Privileged, and Premium workloads, including rejecting requests, waiting for reset, throttling, lowering priority, changing or downgrading the model, or bypassing limits. Metrics are recorded through the metrics server at the user level by default, or customized to any user-profile field or field combination.

For example, if a matched user profile marks a caller as Privileged and their hourly token quota is exceeded under a model-downgrade policy, a gpt-6 request is rewritten to the next configured lower model, such as gpt-4o. 

[Learn about Tokenomics →](tokenomics_scenario.md)

</td>
<td width="33%" valign="top">

### Priority Levels

Priority is the mechanism that lets organizations allocate AI capacity according to business importance. A request's **priority** determines its queue position, which backends it may use, whether it can consume **PTU** or **PayGo** capacity, how aggressively it is retried, and how it is treated during periods of contention. Critical workloads receive stronger reliability guarantees, while less important workloads may be delayed, requeued, or restricted to lower-cost capacity.

Rule of thumb:
* **Service** all workloads
* **Control** costs
* **Prioritize** workloads

[See the FAQ →](../faq/priority-levels.md)

</td>
<td width="33%" valign="top">

### Backend Selection & Failover

The proxy load-balances across regional APIM gateways and direct model endpoints. Named routes preserve your configured failover order—such as trying a primary region before a backup—among eligible backends. Other requests are filtered by path and priority, then distributed using round-robin, random, priority groups, probe latency, or observed response-header latency (TTFB).

Circuit-breaker checks protect every backend call. Probe-latency routing uses active health measurements, while TTFB routing measures actual request responses—making it ideal when health probes aren't configured. On retryable errors, the proxy works through eligible backends while skipping open circuits, bounded by your traversal mode, attempt limit, and request TTL. When APIM is in the path, it independently enforces its configured rate limits, content inspection, and policies.

[See the FAQ →](../faq/apim-backend-routing.md)

</td>

</tr>
<tr>
<td width="33%" valign="top">

### Queueing & Fairness

All requests are filtered through a **priority queue** that favors higher-priority work. `PriorityWorkers` assigns worker preferences rather than reserved pools, and per-user secondary queue priority favors users below their configured share of tracked active requests; neither mechanism guarantees capacity or caps a user's active requests.

[See the FAQ →](../faq/queueing-fairness.md)

</td>

<td width="33%" valign="top">

### Long-Running Requests

Long-running requests don't need to hold a client connection open. When a request runs past a configured timeout, the proxy promotes it to a **background operation**: it returns `202` right away, keeps working, and delivers the result through **Blob Storage** and **Service Bus** status updates. Any API call can opt in, but it matters most for long-running LLM queries that would otherwise risk a timeout.

[See the FAQ →](../faq/async-operation.md)

</td>
<td width="33%" valign="top">

### Observability

The proxy logs full request activity — including AI token usage pulled from streaming responses — to Application Insights, Event Hub, local files, or your own custom code.

[See the FAQ →](../faq/observability-telemetry.md)

</td>
</tr><tr>
<td colspan="3" width="100%" valign="top">

### Resiliency & Autoscaling with ACA

Each replica protects itself and signals its health to ACA. On the inbound side, **backpressure** progressively delays requests as the replica saturates; on the backend side, a **circuit breaker** stops sending traffic to a failing backend until it recovers.

ACA makes all scaling decisions using the proxy's `/startup`, `/liveness`, and `/readiness` probes — it **scales out** when connections per replica cross a configured threshold, recycles replicas under sustained backpressure, and gives scaled-in replicas a grace period to **drain** active connections before shutdown.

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
