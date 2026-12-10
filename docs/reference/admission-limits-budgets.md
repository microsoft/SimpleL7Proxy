# Admission Limits and Budgets

| Attribute | Value |
|-----------|-------|
| **Version** | 1.1 |
| **Last Updated** | 2026-12-10 |
| **Owner** | SimpleL7Proxy maintainers |
| **Review Cycle** | Quarterly |
| **Compliance Tags** | access-control, cost-control, fail-closed |

## Summary

Admission control refuses a request **before it is queued or sent to any backend** when the verified caller has no grant, would exceed a token limit, or would exceed a dollar budget. Usage is reserved at admission, settled from reported provider usage, and never treated as zero when usage is missing.

> **TL;DR**
> - **Admission is off by default.** Set `AdmissionMode=enforce` and an `AdmissionPolicy` document to turn it on; nothing changes until you do.
> - **Scope comes only from a validated bearer token's caller app ID.** Client identity, user or priority headers never select or merge a budget.
> - **The built-in `memory` ledger is per replica and resets on restart.** Enforce mode refuses every request with `ledger_not_durable` unless `AdmissionAllowEphemeralLedger=true`. Production financial enforcement REQUIRES a durable ledger (see [Durable ledger contract](#durable-ledger-contract)).

> [!NOTE]
> **Units used in this doc:** tokens are model tokens; dollar amounts are USD; windows are UTC calendar hour, day and month; `AdmissionMaxBodyBytes` is bytes; `AdmissionBodyReadTimeoutMs` is milliseconds.

---

## Table of Contents

- [Scope and Applicability](#scope-and-applicability)
- [Settings Reference](#settings-reference)
- [Request Pipeline](#request-pipeline)
- [Granting Access to a Caller](#granting-access-to-a-caller)
- [Limiting Tokens](#limiting-tokens)
- [Enforcing Dollar Budgets](#enforcing-dollar-budgets)
- [Bounding Retries and Downstream Fan-out](#bounding-retries-and-downstream-fan-out)
- [Settlement Rules](#settlement-rules)
- [Publishing a Policy Version](#publishing-a-policy-version)
- [Observing Before Enforcing](#observing-before-enforcing)
- [Refusal Reasons](#refusal-reasons)
- [Events and Headers](#events-and-headers)
- [Durable Ledger Contract](#durable-ledger-contract)
- [Worked Example](#worked-example)
- [Validation and Compliance](#validation-and-compliance)
- [Known Gaps](#known-gaps)
- [Version History](#version-history)

---

## Scope and Applicability

| In scope | Out of scope |
|----------|--------------|
| Synchronous requests accepted by the proxy listener | Health and status-check requests (never admitted or charged) |
| Caller grants, token limits and dollar budgets per caller app, model and operation | A durable multi-replica ledger (interface only; see [Known Gaps](#known-gaps)) |
| Per-user limits keyed by a pseudonymous, caller-namespaced attribute | Policy authoring, signing and publication tooling |
| Reservation, per-attempt settlement and release | Usage reporting from downstream gateways (for example APIM retries) |

**Dependencies:** inbound bearer validation (`ValidateAuthConfig` in OAuth2 or mixed mode) MUST be enabled for any request to carry a verified caller app ID. Without it, every enforced request is refused with `caller_unverified`.

---

## Settings Reference

| App Configuration Key | Env Var | Reload | Default | Meaning |
|---|---|---|---|---|
| `Admission:Mode` | `AdmissionMode` | Cold | `off` | `off`, `observe` or `enforce` (case-insensitive). Any other value refuses every request with `admission_mode_invalid`. |
| `Admission:Policy` | `AdmissionPolicy` | Warm | `""` | Policy JSON document (schema 1). Empty means no policy; enabled modes then refuse with `policy_unavailable`. |
| `Admission:Ledger` | `AdmissionLedger` | Cold | `memory` | `memory`, or the full type name of an `IAdmissionLedger` implementation in the proxy assembly. A type that cannot be created installs a ledger that refuses every reservation (`ledger_unavailable`). |
| `Admission:AllowEphemeralLedger` | `AdmissionAllowEphemeralLedger` | Cold | `false` | Permits enforce mode with a non-durable ledger. Test and single-replica evaluation only. |
| `Admission:MaxBodyBytes` | `AdmissionMaxBodyBytes` | Cold | `16777216` | Largest request body read for estimation. A larger declared `Content-Length` is refused with `body_too_large` (413) in enforce mode and forwarded unread in observe mode. A body that grows past the limit while being read is refused in every mode. |
| `Admission:BodyReadTimeoutMs` | `AdmissionBodyReadTimeoutMs` | Cold | `5000` | Time allowed to read the body at admission. Expiry refuses with `body_read_timeout` (408) in every enabled mode. |

> [!NOTE]
> Bodies are read on background tasks, never on the listener's accept loop, so a slow upload delays only its own request. At most `MaxQueueLength` reads run at once. A request beyond that limit is refused with `admission_busy` (503) in enforce mode and forwarded unread in observe mode.

### Policy document (schema 1)

| Field | Required | Default | Rule |
|---|---|---|---|
| `schema` | Yes | — | MUST be `1`. |
| `version` | Yes | — | 1–64 characters: letters, digits, `.`, `_`, `:`, `-`. A version MUST NOT be republished with different content. |
| `scopes[]` | Yes | — | At least one. Each scope is unique by `caller` + `model` + `operation`. |
| `scopes[].caller` | Yes | — | Caller application GUID, or `*` (each verified caller still gets its own ledger key). |
| `scopes[].model` | Yes | — | Model name (case-insensitive) or `*`. |
| `scopes[].operation` | No | `*` | Catalog API name, catalog ID or identity such as `OpenAIChatCompletions` or `OpenAIResponses`, or `*`. Paths that are not a catalog API match only `*`. |
| `scopes[].maxInputTokens` | No | none | Refuses larger estimated input with `input_exceeds_grant`. |
| `scopes[].maxOutputTokens` | No | none | Requires an explicit output bound in the request no larger than this value. |
| `scopes[].limits` | No | none | `hourlyTokens`, `dailyTokens`, `monthlyTokens`, `hourlyUsd`, `dailyUsd`, `monthlyUsd` (non-negative). |
| `scopes[].userLimits` | No | none | Same fields as `limits`, applied per pseudonymous user within the caller. Requires `userAttribute`. |
| `userAttribute.header` | With `userLimits` | none | Header carrying the caller's own user attribute (maximum 256 characters). |
| `priceUnit` | With `prices` | none | `usdPerToken` or `usdPerMillionTokens`. |
| `prices.<model>` | For dollar limits | none | `input`, `output` (required) and `cachedInput` (defaults to `input`). |
| `estimation.inputBytesPerToken` | No | `1` | Bytes per input token, from 0.25 to 16. Lower is more conservative. |
| `estimation.defaultMaxOutputTokens` | No | none | Output bound (at most 1,000,000,000) used when the request has none and no matching scope sets `maxOutputTokens`. It is multiplied by the request's `n` or `candidateCount`. |
| `estimation.maxPaidAttempts` | No | `1` | Paid dispatch slots per request, 1–10. |
| `estimation.downstreamAttemptsPerDispatch` | No | `1` | Worst-case provider attempts per proxy dispatch, 1–10. |

> [!WARNING]
> Unknown properties, negative limits, duplicate scopes, non-GUID callers, `userLimits` without `userAttribute`, and a dollar limit on a model without a price are all rejected. A rejected document never activates; the last valid version stays active.

---

## Request Pipeline

**Admission runs after bearer validation and before queue insertion; dispatch checks run before every backend attempt.**

```text
client ──► listener ──► bearer validation ──► ADMISSION ─┬─ refuse ──► 4xx/5xx + S7P-Admission-* headers (backend never called)
                         (caller app ID)      │          └─ allow ───► queue ──► worker
                                              │                                    │
                                              │  reserve slot 1 (all keys, all     ▼
                                              │  windows, atomic)            DISPATCH CHECK ─┬─ refuse ──► 403, no backend call
                                              │                              (per attempt)   └─ allow ───► backend attempt
                                              │                                                             │
                                              ▼                                                             ▼
                                        ledger ◄──────────── settle: actual usage │ retain │ release ◄── attempt end / response end / request end
```

1. **Admit** — read the body (bounded), estimate tokens and cost, match scopes, and reserve slot 1 atomically across every key and window.
2. **Dispatch check** — before each backend attempt, reuse an unused slot or reserve a new one up to `maxPaidAttempts`; refuse if the grant was revoked or a substituted model costs more than the reservation at the admission policy's prices.
3. **Settle** — replace the reservation with reported usage, retain it when the provider may have worked, or release it when no provider work occurred.

---

## Granting Access to a Caller

**A request is admitted only when a scope matches its verified caller app ID, model and operation.**

```json
{ "schema": 1, "version": "2026-12-10.1",
  "scopes": [ { "caller": "11111111-1111-1111-1111-111111111111", "model": "gpt-4o", "limits": { "dailyTokens": 2000000 } } ] }
```

- The caller is taken only from a validated bearer token. A missing or invalid token is `caller_unverified` (403).
- The model is the top-level `model` field of the JSON body; the operation is the catalog API identified from the request path. A body without a top-level `model` (for example a Gemini path that carries the model in the URL) matches only `"model": "*"` scopes.
- Every matching scope applies; the strictest limit on each ledger key wins.

> [!TIP]
> **Symptom:** every request returns `403 caller_unverified`. **Cause:** inbound OAuth2 validation is disabled or the token has no app ID claim. **Check:** `ValidateAuthConfig` mode and the `S7P-Admission-Reason` response header.

---

## Limiting Tokens

**The estimate reserved at admission is input tokens plus the request's maximum output, multiplied by worst-case downstream attempts.**

```text
inputTokens  = ceil(bodyBytes / inputBytesPerToken)
outputTokens = (max(max_tokens, max_completion_tokens, max_output_tokens, generationConfig.maxOutputTokens) or defaultMaxOutputTokens) × max(n, candidateCount)
slotTokens   = (inputTokens + outputTokens) × downstreamAttemptsPerDispatch
```

- A request is refused with `token_limit_exceeded` (429) when `used + reserved + slotTokens > limit` for any key and window.
- When a scope sets `maxOutputTokens`, the request MUST carry an explicit output bound (`output_bound_required`, 400) no larger than the grant (`output_bound_exceeds_grant`, 400). The proxy does not rewrite request bodies.
- A body that repeats `model`, an output bound, `n` or `generationConfig` is refused with `request_ambiguous` (400), because a backend may read a different duplicate than admission.
- Concurrent reservations are serialized inside the ledger, so parallel requests never push recorded usage past a limit.

> [!TIP]
> **Symptom:** `429 token_limit_exceeded` while reported usage looks low. **Cause:** in-flight reservations count until settled, and `inputBytesPerToken=1` deliberately overestimates input. **Check:** `S7P-Admission-Window` and `S7P-Admission-Reset` headers, and `EstimatedTokens` in the `S7P-Admission` event.

---

## Enforcing Dollar Budgets

**A dollar budget is checked against a priced reservation; an unknown price never counts as $0.**

```json
"priceUnit": "usdPerMillionTokens",
"prices": { "gpt-4o": { "input": 2.50, "cachedInput": 1.25, "output": 10.00 } }
```

- `attemptUsd = inputTokens × max(input, cachedInput) + outputTokens × output`; the slot amount multiplies this by `downstreamAttemptsPerDispatch`.
- In enforce mode, a request for a model without a price is refused with `price_unknown` (403) whenever any matching scope has a dollar limit.
- Exceeding a dollar limit is `budget_exceeded` (429).
- **Prices are pinned to the policy version that admitted the request.** The reservation, any model-substitution quote and the settlement all use that version's prices; a later policy never re-prices admitted work. Grants are still re-checked against the active policy before each dispatch.

> [!WARNING]
> **Observe mode is not enforcement.** It admits unpriced requests, records their tokens as unpriced, and reports `would-deny` with reason `price_unknown`.

---

## Bounding Retries and Downstream Fan-out

**Each proxy dispatch reserves a paid slot; a gateway behind the proxy can multiply provider attempts, so the slot covers the configured worst case.**

```json
"estimation": { "maxPaidAttempts": 2, "downstreamAttemptsPerDispatch": 2 }
```

- `maxPaidAttempts` caps proxy-level paid dispatches per request; the next attempt is refused with `paid_attempts_exhausted` (403).
- A slot whose attempt was declined (HTTP 300–499 except 408 and 499) is reused by the next attempt instead of reserving a new one, but only when `downstreamAttemptsPerDispatch=1`.
- When `downstreamAttemptsPerDispatch` > 1, usage for the unreported downstream attempts is charged at the per-attempt estimate during settlement. Missing downstream usage is unknown, not zero.

> [!NOTE]
> A single proxy attempt routed through a gateway that fails over on 429 can produce two provider attempts. Set `downstreamAttemptsPerDispatch` to the gateway's maximum retry fan-out until that gateway reports per-attempt usage.

---

## Settlement Rules

**A slot is settled exactly once: actual usage when reported, retained when the provider may have done work, released only when no provider work occurred.**

| Slot outcome | Settlement | Ledger effect |
|---|---|---|
| Never dispatched (refused, expired in queue, not enqueued) | Released | Reservation removed |
| Response with reported usage | Actual | Reservation replaced by `max(total, input + output)` tokens, priced at the admission policy's price for the model that slot was dispatched with, plus the estimate for `downstreamAttemptsPerDispatch − 1` unreported attempts |
| Response without reported usage, cancellation, timeout, network error, 408/499/5xx | Retained | Reservation stays charged |
| Declined (300–499 except 408 and 499) with one downstream attempt | Slot reused or Released | Reservation reused for the next attempt or removed at request end |
| Dispatched model has no price in the admission policy but the scope requires one | Retained | Reservation stays charged, even if a later policy adds a price |

> [!NOTE]
> Each slot records the model it was dispatched with. A refused later dispatch, or a grant revoked after dispatch, never changes how an earlier slot is priced.

> [!WARNING]
> Retained reservations are conservative by design. Reconciling them with provider billing is a durable-ledger responsibility (see [Known Gaps](#known-gaps)).

---

## Publishing a Policy Version

**Only a complete, validated document activates, and every decision carries the active version.**

```text
AdmissionPolicy = {"schema":1,"version":"2026-12-10.2", ...}   # Warm: applied on the next App Configuration refresh
```

- `AdmissionPolicy` is a Warm setting; a valid new version replaces the active one atomically.
- An invalid document, or an existing version with different content, is rejected and logged; the previous version stays active.
- When a policy is active, decision events and refusals include its validated version. No version is invented when a policy is unavailable.

> [!WARNING]
> Last-good retention means an **invalid** revocation leaves the old grant active. Validate documents before publishing them.

---

## Observing Before Enforcing

**Observe mode runs every check, records usage, and never refuses on policy grounds.**

```text
AdmissionMode = observe
```

- Refusals become decision `would-deny` with the same reason; the request continues with status 200.
- Reservations are recorded even past limits, so observed usage reflects real demand.
- Body read failures (`body_read_timeout`, `body_read_failed`, and `body_too_large` while reading) and `admission_mode_invalid` still refuse in observe mode.

> [!TIP]
> **Symptom:** observe mode shows `ledger_not_durable`. **Cause:** the `memory` ledger is in use. **Check:** this is expected; it becomes a refusal only in enforce mode.

---

## Refusal Reasons

| Reason | Status | Stage | Meaning |
|---|---|---|---|
| `admission_mode_invalid` | 503 | Admit, dispatch | `AdmissionMode` is not `off`, `observe` or `enforce` |
| `policy_unavailable` | 503 | Admit, dispatch | No valid policy is active |
| `caller_unverified` | 403 | Admit | No validated bearer caller app ID |
| `body_too_large` | 413 | Admit | Body exceeds `AdmissionMaxBodyBytes` |
| `body_read_timeout` | 408 | Admit | Body not read within `AdmissionBodyReadTimeoutMs` |
| `body_read_failed` | 400 | Admit | Body could not be read |
| `admission_busy` | 503 | Admit | `MaxQueueLength` body reads are already in progress |
| `request_ambiguous` | 400 | Admit | The body repeats `model`, an output bound, `n` or `generationConfig` |
| `ledger_not_durable` | 503 | Admit | Enforce mode with a non-durable ledger and `AdmissionAllowEphemeralLedger=false` |
| `no_grant` | 403 | Admit | No scope matches caller, model and operation |
| `input_exceeds_grant` | 413 | Admit | Estimated input exceeds `maxInputTokens` |
| `output_bound_invalid` | 400 | Admit | Output bound or `n` is not a valid positive integer |
| `output_bound_required` | 400 | Admit | No output bound in the request and none configured |
| `output_bound_exceeds_grant` | 400 | Admit | Output bound exceeds `maxOutputTokens` |
| `user_attribute_required` | 400 | Admit | A matching scope has `userLimits` and the attribute header is missing |
| `user_attribute_invalid` | 400 | Admit | The attribute exceeds 256 characters |
| `price_unknown` | 403 | Admit, dispatch | A dollar limit applies and the model has no price |
| `token_limit_exceeded` | 429 | Admit | A token limit would be exceeded |
| `budget_exceeded` | 429 | Admit | A dollar limit would be exceeded |
| `ledger_unavailable` | 503 | Admit, dispatch | The ledger could not confirm the reservation |
| `admission_state_missing` | 403 | Dispatch | A request reached a worker without an admission reservation |
| `grant_revoked` | 403 | Dispatch | The active policy no longer grants the model |
| `model_substitution_exceeds_reservation` | 403 | Dispatch | A substituted model is not granted on the same keys or costs more than the reservation |
| `paid_attempts_exhausted` | 403 | Dispatch | `maxPaidAttempts` slots are used |

---

## Events and Headers

**Admission custom events export the decision, not the request.** Only events created by the admission controller can emit the admission schema. The Event Hub/file/custom clients and custom Application Insights event share this projection.

| Event (`Event` field) | Emitted when | Fields |
|---|---|---|
| `S7P-Admission` | Every admission decision | `Decision` (`allow`, `deny`, `would-deny`), enumerated `Reason`, optional nonnegative `EstimatedTokens` and `EstimatedUsd` (or `unpriced`), `Window` and UTC `ResetAt` for a limit refusal |
| `S7P-AdmissionDispatch` | A dispatch check refuses or would refuse | `Decision`, `Reason`, optional `Window` and UTC `ResetAt` |
| `S7P-AdmissionSettlement` | A ticket completes | `Slots`, `SlotsReleased`, `SlotsRetained`, `SlotsDeclined`, `SlotsSettled`, `SettlementErrors` (0-10); estimates and slot returns are not reported provider consumption |

- Events use event type `CustomEvent`; include `custom` in `LogToEvents` to emit them.
- Common fields when available: `Mode`, `LedgerDurable`, `PolicyVersion` from the policy used for the decision/ticket, catalog `Operation`, approved `Model`/`DispatchModel`, verified `ValidatedCallerAppId` and configured `MatchedRoute`. `Ledger` is emitted only for `memory` and `unavailable`; arbitrary ledger names, reservation IDs, ledger keys, raw `Route` and dictionary `CallerAppId` are not exported. A custom logger cannot add them back.
- Use non-sensitive policy revision labels (1-64 allowed characters). Model labels require `EventModelLabels`; no match means the field is absent. Join using the projected `MID`, not the original request ID, URL or user. See [Observability](../concepts/observability.md) for aliases and correlation.
- Pre-queue refusals add response headers `S7P-Admission-Decision`, `S7P-Admission-Reason`, `S7P-Admission-Policy-Version` (when available), and, for limit refusals, `S7P-Admission-Window` and `S7P-Admission-Reset` (UTC ISO 8601). Dispatch and settlement events identify the reservation ticket's policy revision; they do not prove which revision was active later.
- The request's internal `S7P-Admission-*` properties do not expand the schema of other event types. Migrate consumers of those internal fields to the dedicated admission event. Ordinary `ILogger` and SDK automatic instrumentation are separate from this projection.

---

## Durable Ledger Contract

**A production ledger MUST implement `IAdmissionLedger` with shared, restart-safe, atomic state and MUST report `IsDurable=true`.**

| Requirement | Rule |
|---|---|
| Atomicity | `TryReserveAsync` MUST reserve all keys and all windows or none. |
| Idempotency | Reservation ID + slot MUST be the idempotency key; a repeat returns `AlreadyReserved` without charging again. |
| Exactly-once settlement | `SettleAsync` MUST change usage at most once per reservation ID + slot. |
| Window accounting | Settlement MUST adjust the hour, day and month buckets of the original reservation timestamp. |
| Fail closed | When the backing store cannot confirm a reservation, the ledger MUST return `Unavailable`, never `Reserved`. |
| Shared state | State MUST be shared across replicas and survive restarts. |
| Unpriced tracking | Unpriced amounts MUST be tracked as tokens and MUST NOT be counted as $0 against dollar limits. |

> [!NOTE]
> The built-in `memory` ledger satisfies atomicity, idempotency and exactly-once settlement within one process only. Its state is lost on restart, so a restarted replica starts with zero usage, and each replica enforces limits independently.

---

## Worked Example

Policy: caller `1111…` on `gpt-4o`, `hourlyTokens: 2000`, `hourlyUsd: 1.00`, prices `2.50 / 1.25 / 10.00` per million, `inputBytesPerToken: 4`, `downstreamAttemptsPerDispatch: 2`. Each request has a 400-byte body with `max_tokens: 500`.

| Step | Event | Calculation | Hourly tokens after | Result |
|---|---|---|---|---|
| 1 | Request A admitted | input `400/4 = 100`, output `500`, slot `(100+500) × 2 = 1200` tokens, `$0.00525 × 2 = $0.0105` | 1200 reserved | Allowed |
| 2 | Request B arrives while A runs | `1200 + 1200 = 2400 > 2000` | 1200 | `429 token_limit_exceeded`, backend not called |
| 3 | A completes: usage 80 in, 120 out | actual `200` + one unreported downstream attempt `600` = `800` | 800 | Settled once |
| 4 | Request C arrives | `800 + 1200 = 2000 ≤ 2000` | 2000 reserved | Allowed |
| 5 | C cancelled after dispatch, no usage | slot retained | 2000 | Charged conservatively |
| 6 | Proxy restarts (`memory` ledger) | usage lost | 0 | Next request allowed (in-memory limitation) |

---

## Validation and Compliance

| Check | Method | Expected result |
|---|---|---|
| Disabled mode is unchanged behavior | `AdmissionTests.Off_AdmitAndWorkerHooksAreNoOps` | No reservation, no headers, no events |
| Refusal happens before the backend | `Admission_EnforceWithoutVerifiedCaller_RefusesBeforeBackend` (integration) | 403 `caller_unverified`, `S7P-Admission` event, backend never called |
| Concurrent reservations never overshoot | `Enforce_ConcurrentReservations_NeverOvershootLimit` | Reserved total ≤ limit |
| Callers never merge | `WildcardCaller_ConcurrentCallers_AreIsolated` | Separate keys per caller |
| Unknown price fails closed | `UnknownPrice_EnforceRefuses_ObserveRecordsUnpricedTokens` | 403 in enforce; unpriced tokens recorded in observe |
| Ledger loss fails closed | `LedgerUnavailableOrEphemeral_FailsClosed` | 503 `ledger_unavailable` / `ledger_not_durable` |
| No zero-usage on cancellation | `CancellationOrMissingUsageAfterDispatch_RetainsReservation` | Reservation stays charged |
| Settings load from environment | `EnvironmentVariables_ConfigureAdmission` | Every admission variable applied |
| Slow uploads never block the listener | `Admission_SlowUpload_DoesNotBlockOtherRequests` (integration) | Another request is answered while one upload stalls |
| Duplicate properties cannot hide a bound | `DuplicateProperties_AreRefusedAsAmbiguous` | 400 `request_ambiguous`, nothing reserved |
| Settlement never uses a later policy's prices | `Settlement_UsesAdmissionPrices_AfterPolicyChange`, `Settlement_PriceAddedAfterAdmission_StaysUnpricedAndRetained` | Admission-time USD after a price change or revocation; unpriced admissions stay retained |
| A slot is charged as the model it was quoted for | `ModelSubstitution_ChargesTheQuotedModelAtAdmissionPrices` | Substitute settled at its admission-time price; a refused later dispatch does not change an earlier slot's model |

Run: `dotnet test/RegressionTests/bin/Debug/net10.0/SimpleL7Proxy.Test.dll --filter "FullyQualifiedName~Admission"` after building the test project. The integration case requires Python 3 (`CIRCUIT_BREAKER_TEST_PYTHON`) and permission to bind a local HTTP listener.

---

## Known Gaps

> [!WARNING]
> **The in-memory ledger is not production financial enforcement.** It is per replica and resets on restart.

- **Durable ledger:** no shared, restart-safe implementation ships; custom ledgers MUST currently live in the proxy assembly.
- **Policy publication:** activation trusts the configuration source; authenticated publication and signed versions are not implemented.
- **Async requests:** admission state is not persisted with async requests; rehydrated async work without in-process admission state is refused with `admission_state_missing` in enforce mode. Background status checks are not charged.
- **Downstream usage:** gateways behind the proxy do not report per-attempt usage; `downstreamAttemptsPerDispatch` is a worst-case bound, not a measurement.
- **Body buffering:** admitted bodies stay in memory while queued, so peak memory can reach `MaxQueueLength` × `AdmissionMaxBodyBytes`. Size these settings together.
- **Retry-After:** refusals currently use the proxy's generic `Retry-After` value, not the window reset time.

---

## Version History

| Version | Date | Changes | Author |
|---------|------|---------|--------|
| 1.0 | 2026-12-10 | Initial admission-time token limits and dollar budgets | SimpleL7Proxy maintainers |
| 1.1 | 2026-12-10 | Prices pinned to the admitting policy version; each slot settles as the model it was dispatched with | SimpleL7Proxy maintainers |
