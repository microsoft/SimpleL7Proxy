# SimpleL7Proxy

Depending on whether you are serving live users, high-priority business workflows, or low-priority background jobs, you will likely want control over when, where, and how your traffic is fulfilled. AI backends can throttle, regions can become constrained, and models eventually reach the end of their lifecycle. These are some of the reasons teams place a proxy in front of their AI services. The questions below are the ones most teams ask when deciding whether this approach fits their architecture.  After deployment, you'll also want to have visibility on usage. 

<table><tr>
<td style="border: thin white line"><a href="https://www.youtube.com/watch?v=sHvhYOcZa7o"><img src="youtube-video.png" alt="Watch the video" width="480"></a></td>
<td><a href="https://youtu.be/-2j1-Ku9TkY"><img src="tokenomics-usage.png" alt="Watch the video" width="480"></a></td>
</tr></table>

## Where do you want to start?

### Observe metadata without Tokenomics enforcement

`ObserveRequestMetadata=false` is a cold, default-off setting (`Logging:ObserveRequestMetadata` in App Configuration).
When enabled with `TokenomicsEnable=false`, it observes the request model and the existing response processor's usage;
it does not change request bytes, routing, model selection, headers, admission, retries, or metrics submission.

```text
TokenomicsEnable=false
ObserveRequestMetadata=true
EventModelLabels=gpt-4o,gpt-4o-mini
```

Only allowlisted models appear in the existing `Model` event field; an empty allowlist emits no model.
Existing `LogToEvents`/`LogToAI` selectors still control export: select `tokenomics` to receive request-outcome summaries.
Choose a usage-capable backend processor to observe provider counts; observation does not select or replace the processor.
For responses copied by the default pass-through processor, the separate cold, default-off `ObservePassThroughUsage=true`
(`Logging:ObservePassThroughUsage`) reads usage counts from successful unencoded JSON and event-stream bodies after each chunk is
written. Scanning is synchronous and adds CPU work before each write returns; it changes no response bytes, write or flush ordering, headers, processor selection or admission settlement. It fills only the existing usage event fields, keeps fixed per-response state,
and is ignored when Tokenomics is enabled or another processor is selected. Event streams count only a final usage record
(an OpenAI-style chunk before `[DONE]`, Anthropic `message_delta`, or a terminal Responses event); a stream that ends early stays unknown.
Anthropic Messages bodies use Anthropic counting even without a model label, and cache counters the selected rules would ignore leave usage unknown.
With `ObserveRequestMetadata=true` and `TokenomicsEnable=false`, the explicit `Tokenomics` processor also reports Messages usage without requiring `ObservePassThroughUsage`.
Input includes cache reads and writes; cached tokens are reads only. An output-only stream or a `message_start` without final output stays unknown on both events. Reporting does not alter admission settlement.
`UsageAvailable` is true only for complete, valid input/output usage (including measured zero).
These validity checks also apply with Tokenomics enabled; the observation switch does not disable them.
Model-based normalization rejects invalid counters recognized by any provider map; a preferred or fallback schema cannot hide them.
The `OpenAI` processor forwards only counters present on the wire, so a prompt-only or usage-free response is never reported as measured zero.
Missing, partial, malformed, or invalid usage is unknown, not zero. Policy decisions and request outcomes carry the request's HTTP method.
With pass-through usage observation enabled, `ObservePassThroughModel=true` and an exact `EventResponseModelMap` can add
`ResponseModel` when a valid request object omits `model`. This is an estimate label, not a request model or priced spend.
`UserAlias` and `CallerFeature` are separately opt-in reporting fields scoped to the verified caller app.
**An alias key alone no longer enables user attribution.** See [attribution and estimate settings](docs/concepts/observability.md#attribute-calls-without-changing-policy).
Companion labels mixed aggregates partial, leaves unknown chart gaps,
uses `MatchedRoute` when raw paths are absent, and groups validated caller applications separately from users.
Keep `AdmissionMode=off` unless admission enforcement has been independently qualified.

<table>
<tr>
<td width="33%" valign="top">

### [🔍 Understand the proxy](docs/concepts/README.md)
Architecture, components, and how requests flow end to end.

**For:** architects and evaluators deciding whether to adopt.

</td>
<td width="33%" valign="top">

### [🚀 Get it running](docs/getting-started/README.md)
Choose a deployment path for Azure Container Apps, Kubernetes, or local development.

**For:** operators and developers doing a first deployment.

</td>
<td width="33%" valign="top">

### [⚙️ Configure backends and settings](docs/how-to/README.md)
Environment variables, host setup, load balancing, and hot-reload settings.

**For:** operators tuning a running deployment.

</td>
</tr>
<tr>
<td width="33%" valign="top">

### [🧪 Try a proof of concept](docs/pocs/README.md)
Run guided scenarios for failover, priority routing, chargeback, and security.

**For:** engineers validating behavior or preparing a demo.

</td>
<td width="33%" valign="top">

### [🔧 Diagnose a problem](docs/troubleshooting/README.md)
Find your symptom — 429s, 503s, a stuck circuit breaker, async not completing — and fix it fast.

**For:** anyone debugging broken or unexpected behavior.

</td>
<td width="33%" valign="top">

### [💻 Develop and contribute](docs/contributing/README.md)
Run from source, understand the internals, and contribute changes.

**For:** developers building on or contributing to the proxy.

</td>
</tr>
</table>

---

> **Not sure where to start?** Run the [Failover POC](docs/pocs/failover.md) first. It demonstrates the core retry behavior and makes the architecture concrete before you read anything else.

> **Looking for the full documentation index?** See the [Documentation hub](docs/README.md).
