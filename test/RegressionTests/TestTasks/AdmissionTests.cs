using System.Net;
using System.Text;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharedParser.Tokenomics.LLM.Usage;
using SimpleL7Proxy.Admission;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
using SimpleL7Proxy.StreamProcessor;

namespace SimpleL7Proxy.Test;

[TestClass]
public sealed class AdmissionTests : IRegressionTestMetadata
{
    private const string CallerA = "11111111-1111-4111-8111-111111111111";
    private const string CallerB = "22222222-2222-4222-8222-222222222222";
    private const string ChatPath = "/v1/chat/completions";
    private const string Chat = "OpenAIChatCompletions";

    public IReadOnlyDictionary<string, RegressionFeature> RegressionFeatures { get; } =
        new Dictionary<string, RegressionFeature>
        {
            ["admission-control"] = new(
                "Security",
                "Admission token limits and dollar budgets",
                "Ensures post-authentication admission refuses over-limit, unpriced or unverifiable requests before queueing and settles reservations conservatively.")
        };

    [TestMethod]
    [RegressionTestCase("admission-control", "Disabled admission leaves requests unchanged", "With Admission:Mode off, no policy, ledger or verified caller is required and no admission state or event is produced.")]
    public async Task Off_AdmitAndWorkerHooksAreNoOps()
    {
        Assert.IsTrue(AdmissionController.TryParseMode("", out var mode));
        Assert.AreEqual(AdmissionMode.Off, mode);
        Assert.AreEqual("off", new ProxyConfig().AdmissionMode);

        var (controller, _, events) = Create("off", policy: null, ledger: new UnavailableAdmissionLedger("down"));
        using var rd = Request(caller: null, Body("gpt-4o", 100));

        await controller.AdmitAsync(rd);
        await controller.BeforeDispatchAsync(rd);
        controller.EndAttempt(rd, null, false);
        await controller.SettleFromResponseAsync(rd, 200);
        await controller.CompleteAsync(rd);

        Assert.IsFalse(controller.Enabled);
        Assert.IsNull(rd.Admission);
        Assert.IsFalse(rd.EventData.ContainsKey("S7P-Admission-Decision"));
        Assert.AreEqual(0, events.Count);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Token limit refuses at admission", "Once an hourly token limit is reserved, the next request is refused with 429 token_limit_exceeded before it can be queued.")]
    public async Task Enforce_TokenLimitReached_RefusesBeforeQueue()
    {
        var body = Body("gpt-4o", 60);
        var perRequest = Estimate(body, 60);
        var policy = Policy(Scope(CallerA, "gpt-4o", limits: $"\"hourlyTokens\": {perRequest * 2}"));
        var (controller, ledger, _) = Create("enforce", policy);

        using var first = Request(CallerA, body);
        using var second = Request(CallerA, body);
        using var third = Request(CallerA, body);
        await controller.AdmitAsync(first);
        await controller.AdmitAsync(second);
        var refused = await Assert.ThrowsExceptionAsync<ProxyErrorException>(() => controller.AdmitAsync(third));

        Assert.AreEqual((HttpStatusCode)429, refused.StatusCode);
        Assert.AreEqual(ProxyErrorException.ErrorType.Rejected, refused.Type);
        Assert.AreEqual("Admission denied: token_limit_exceeded", refused.Message);
        Assert.IsNull(third.Admission);
        Assert.AreEqual("deny", third.EventData["S7P-Admission-Decision"]);
        Assert.AreEqual("v1", third.EventData["S7P-Admission-Policy-Version"]);
        Assert.AreEqual(perRequest * 2, Usage(ledger, CallerA, "gpt-4o").Tokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Parallel admissions cannot overshoot", "Concurrent reservations against one key admit exactly the requests that fit under the limit.")]
    public async Task Enforce_ConcurrentReservations_NeverOvershootLimit()
    {
        var body = Body("gpt-4o", 60);
        var perRequest = Estimate(body, 60);
        const long limit = 1000;
        var (controller, ledger, _) = Create("enforce", Policy(Scope(CallerA, "gpt-4o", limits: $"\"hourlyTokens\": {limit}")));

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            Task.Run(() => controller.EvaluateAsync(Input(CallerA, body)))));

        var admitted = results.Count(r => r.Decision == AdmissionController.DecisionAllow);
        Assert.AreEqual((int)(limit / perRequest), admitted);
        Assert.IsTrue(results.Where(r => r.Refused).All(r => r.Reason == "token_limit_exceeded" && r.StatusCode == 429));
        Assert.IsTrue(Usage(ledger, CallerA, "gpt-4o").Tokens <= limit);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Callers never share a budget", "A wildcard caller grant is a per-caller template: concurrent traffic from two verified callers is accounted and limited separately.")]
    public async Task WildcardCaller_ConcurrentCallers_AreIsolated()
    {
        var body = Body("gpt-4o", 60);
        var perRequest = Estimate(body, 60);
        var (controller, ledger, _) = Create("enforce", Policy(Scope("*", "*", limits: $"\"hourlyTokens\": {perRequest * 3}")));

        var results = await Task.WhenAll(
            Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
                (Caller: i % 2 == 0 ? CallerA : CallerB, Result: await controller.EvaluateAsync(Input(i % 2 == 0 ? CallerA : CallerB, body))))));

        Assert.AreEqual(3, results.Count(r => r.Caller == CallerA && !r.Result.Refused));
        Assert.AreEqual(3, results.Count(r => r.Caller == CallerB && !r.Result.Refused));
        Assert.AreEqual(perRequest * 3, Usage(ledger, CallerA, "*").Tokens);
        Assert.AreEqual(perRequest * 3, Usage(ledger, CallerB, "*").Tokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "User attribute is caller-namespaced", "User limits apply only inside the caller's grant; the same user value under two callers maps to different pseudonymous keys and the raw value is never stored.")]
    public async Task UserLimits_AreNamespacedByCallerAndRequireAttribute()
    {
        var body = Body("gpt-4o", 60);
        var perRequest = Estimate(body, 60);
        var policy = Policy(
            Scope("*", "*", limits: null, userLimits: $"\"hourlyTokens\": {perRequest}"),
            userAttribute: "\"userAttribute\": { \"header\": \"X-App-User\" },");
        var (controller, _, _) = Create("enforce", policy);

        Assert.IsFalse((await controller.EvaluateAsync(Input(CallerA, body, user: "user-1"))).Refused);
        Assert.IsFalse((await controller.EvaluateAsync(Input(CallerB, body, user: "user-1"))).Refused);
        var second = await controller.EvaluateAsync(Input(CallerA, body, user: "user-1"));
        var otherUser = await controller.EvaluateAsync(Input(CallerA, body, user: "user-2"));
        var missing = await controller.EvaluateAsync(Input(CallerA, body, user: null));

        Assert.AreEqual("token_limit_exceeded", second.Reason);
        Assert.IsFalse(otherUser.Refused);
        Assert.AreEqual(400, missing.StatusCode);
        Assert.AreEqual("user_attribute_required", missing.Reason);
        Assert.IsTrue(otherUser.Ticket!.Keys.All(k => !k.Key.Contains("user-2", StringComparison.Ordinal)));
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Only a validated bearer identifies the caller", "Without a validated caller application ID the request is refused, even when client identity headers claim a valid caller.")]
    public async Task UnverifiedCaller_IsRefusedRegardlessOfClientHeaders()
    {
        var (controller, _, _) = Create("enforce", Policy(Scope("*", "*", limits: "\"hourlyTokens\": 100000")));
        using var rd = Request(caller: null, Body("gpt-4o", 10));
        rd.Headers["X-MS-CLIENT-PRINCIPAL-ID"] = CallerA;
        rd.Headers["S7PPriorityKey"] = "high";

        var refused = await Assert.ThrowsExceptionAsync<ProxyErrorException>(() => controller.AdmitAsync(rd));
        var emptyGuid = await controller.EvaluateAsync(Input(Guid.Empty.ToString(), Body("gpt-4o", 10)));
        var notGuid = await controller.EvaluateAsync(Input("caller-a", Body("gpt-4o", 10)));
        var noGrant = await Create("enforce", Policy(Scope(CallerB, "*", limits: null))).Controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 10)));

        Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.AreEqual("Admission denied: caller_unverified", refused.Message);
        Assert.AreEqual("caller_unverified", emptyGuid.Reason);
        Assert.AreEqual("caller_unverified", notGuid.Reason);
        Assert.AreEqual("no_grant", noGrant.Reason);
        Assert.AreEqual(403, noGrant.StatusCode);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Dollar budget refuses priced reservations", "A priced reservation that would exceed an hourly USD budget is refused with 429 budget_exceeded.")]
    public async Task Enforce_DollarBudget_RefusesPricedReservationOverBudget()
    {
        var body = Body("gpt-4o", 60);
        var policy = Policy(
            Scope(CallerA, "gpt-4o", limits: "\"hourlyUsd\": 0.01"),
            prices: "\"priceUnit\": \"usdPerMillionTokens\", \"prices\": { \"gpt-4o\": { \"input\": 10, \"output\": 100 } },");
        var (controller, ledger, _) = Create("enforce", policy);

        var first = await controller.EvaluateAsync(Input(CallerA, body));
        var second = await controller.EvaluateAsync(Input(CallerA, body));

        var expectedUsd = (Body("gpt-4o", 60).Length * 10m / 1_000_000m) + (60 * 100m / 1_000_000m);
        Assert.AreEqual(expectedUsd, first.Estimate!.Value.Usd);
        Assert.IsFalse(first.Refused);
        Assert.AreEqual("budget_exceeded", second.Reason);
        Assert.AreEqual(429, second.StatusCode);
        Assert.AreEqual(AdmissionWindow.Hour, second.Limit!.Window);
        Assert.AreEqual(expectedUsd, Usage(ledger, CallerA, "gpt-4o").Usd);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Unknown prices never count as $0", "Enforce mode refuses a dollar-limited request whose model has no price; observe mode admits it but records the tokens as unpriced.")]
    public async Task UnknownPrice_EnforceRefuses_ObserveRecordsUnpricedTokens()
    {
        var body = Body("mystery-model", 50);
        var policy = Policy(
            Scope(CallerA, "*", limits: "\"hourlyUsd\": 1"),
            prices: "\"priceUnit\": \"usdPerToken\", \"prices\": { \"gpt-4o\": { \"input\": 0.00001, \"output\": 0.0001 } },");

        var enforce = await Create("enforce", policy).Controller.EvaluateAsync(Input(CallerA, body));
        var (observer, ledger, _) = Create("observe", policy);
        var observed = await observer.EvaluateAsync(Input(CallerA, body));

        Assert.AreEqual("price_unknown", enforce.Reason);
        Assert.AreEqual(403, enforce.StatusCode);
        Assert.IsTrue(enforce.Refused);
        Assert.AreEqual(AdmissionController.DecisionWouldDeny, observed.Decision);
        Assert.AreEqual("price_unknown", observed.Reason);
        Assert.IsFalse(observed.Estimate!.Value.Priced);
        var usage = Usage(ledger, CallerA, "*");
        Assert.AreEqual(0m, usage.Usd);
        Assert.AreEqual(Estimate(body, 50), usage.UnpricedTokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Ledger failures fail closed", "An unavailable or throwing ledger refuses with 503 ledger_unavailable, and a non-durable ledger refuses with ledger_not_durable unless explicitly allowed.")]
    public async Task LedgerUnavailableOrEphemeral_FailsClosed()
    {
        var policy = Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000"));
        var body = Body("gpt-4o", 10);

        var unavailable = await Create("enforce", policy, new UnavailableAdmissionLedger("down")).Controller.EvaluateAsync(Input(CallerA, body));
        var throwing = await Create("enforce", policy, new ThrowingLedger()).Controller.EvaluateAsync(Input(CallerA, body));
        var ephemeral = await Create("enforce", policy, new InMemoryAdmissionLedger(), allowEphemeral: false).Controller.EvaluateAsync(Input(CallerA, body));
        var observed = await Create("observe", policy, new InMemoryAdmissionLedger(), allowEphemeral: false).Controller.EvaluateAsync(Input(CallerA, body));

        Assert.AreEqual("ledger_unavailable", unavailable.Reason);
        Assert.AreEqual(503, unavailable.StatusCode);
        Assert.AreEqual("ledger_unavailable", throwing.Reason);
        Assert.AreEqual("ledger_not_durable", ephemeral.Reason);
        Assert.AreEqual(503, ephemeral.StatusCode);
        Assert.IsFalse(observed.Refused);
        Assert.AreEqual("ledger_not_durable", observed.Reason);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Missing policy or invalid mode fails closed", "Enforce mode without an active policy refuses with policy_unavailable; an unrecognized mode refuses every request with admission_mode_invalid.")]
    public async Task MissingPolicyOrInvalidMode_FailsClosed()
    {
        var body = Body("gpt-4o", 10);

        var noPolicy = await Create("enforce", policy: null).Controller.EvaluateAsync(Input(CallerA, body));
        var (typo, _, _) = Create("enforced", Policy(Scope(CallerA, "*", limits: null)));
        var invalidMode = await typo.EvaluateAsync(Input(CallerA, body));
        var observeNoPolicy = await Create("observe", policy: null).Controller.EvaluateAsync(Input(CallerA, body));

        Assert.AreEqual("policy_unavailable", noPolicy.Reason);
        Assert.AreEqual(503, noPolicy.StatusCode);
        Assert.IsTrue(typo.Enabled);
        Assert.AreEqual("admission_mode_invalid", invalidMode.Reason);
        Assert.IsTrue(invalidMode.Refused);
        Assert.IsFalse(observeNoPolicy.Refused);
        Assert.AreEqual("policy_unavailable", observeNoPolicy.Reason);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "A partly read body is never forwarded", "When a body read fails after consuming the stream, the request is refused in every mode before any other admission check.")]
    public async Task ConsumedBodyFailure_RefusesInEveryMode()
    {
        AdmissionInput Failed(string? caller) => Input(caller, string.Empty) with
        {
            FailureStatus = 413,
            FailureReason = "body_too_large",
            FailureRefusesInAllModes = true
        };

        var observeNoPolicy = await Create("observe", policy: null).Controller.EvaluateAsync(Failed(CallerA));
        var observeUnverified = await Create("observe", Policy(Scope(CallerA, "*", limits: null))).Controller.EvaluateAsync(Failed(null));
        var observeUnread = await Create("observe", Policy(Scope(CallerA, "*", limits: null))).Controller.EvaluateAsync(
            Input(CallerA, string.Empty) with { FailureStatus = 503, FailureReason = "admission_busy" });

        Assert.IsTrue(observeNoPolicy.Refused);
        Assert.AreEqual("body_too_large", observeNoPolicy.Reason);
        Assert.AreEqual(413, observeNoPolicy.StatusCode);
        Assert.IsTrue(observeUnverified.Refused);
        Assert.AreEqual("body_too_large", observeUnverified.Reason);
        Assert.IsFalse(observeUnread.Refused);
        Assert.AreEqual("admission_busy", observeUnread.Reason);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Admission settings load from environment variables", "Every admission setting is mapped from its environment variable so a deployment can enable admission without App Configuration.")]
    public void EnvironmentVariables_ConfigureAdmission()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AdmissionPolicy"] = Policy(Scope(CallerA, "*", limits: null)),
            ["AdmissionMode"] = "enforce",
            ["AdmissionLedger"] = "custom",
            ["AdmissionAllowEphemeralLedger"] = "true",
            ["AdmissionMaxBodyBytes"] = "1024",
            ["AdmissionBodyReadTimeoutMs"] = "250"
        };

        var defaults = ConfigParser.ApplyEnv(new Dictionary<string, string>(), new ProxyConfig());
        var configured = ConfigParser.ApplyEnv(env, new ProxyConfig());

        Assert.AreEqual("off", defaults.AdmissionMode);
        Assert.AreEqual("", defaults.AdmissionPolicy);
        Assert.AreEqual(env["AdmissionPolicy"], configured.AdmissionPolicy);
        Assert.AreEqual("enforce", configured.AdmissionMode);
        Assert.AreEqual("custom", configured.AdmissionLedger);
        Assert.IsTrue(configured.AdmissionAllowEphemeralLedger);
        Assert.AreEqual(1024, configured.AdmissionMaxBodyBytes);
        Assert.AreEqual(250, configured.AdmissionBodyReadTimeoutMs);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Only complete validated policy versions activate", "Invalid documents never activate, the last valid version stays active, and a version cannot be republished with different content.")]
    public async Task PolicyActivation_RetainsLastGoodVersion()
    {
        var (controller, _, events) = Create("enforce", Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 1000"), version: "v1"));

        Assert.IsFalse(controller.TryActivatePolicy(Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": -1"), version: "v2"), out var negative));
        Assert.IsFalse(controller.TryActivatePolicy(Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 5"), version: "v1"), out var republished));
        Assert.AreEqual("v1", controller.ActivePolicy!.Version);
        StringAssert.Contains(negative, "must not be negative");
        StringAssert.Contains(republished, "republished");

        Assert.IsTrue(controller.TryActivatePolicy(Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 5"), version: "v2"), out _));
        using var rd = Request(CallerA, Body("gpt-4o", 10));
        var refused = await Assert.ThrowsExceptionAsync<ProxyErrorException>(() => controller.AdmitAsync(rd));

        Assert.AreEqual("Admission denied: token_limit_exceeded", refused.Message);
        Assert.AreEqual("v2", rd.EventData["S7P-Admission-Policy-Version"]);
        Assert.AreEqual("v2", events.Single()["PolicyVersion"]);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Policy validation rejects ambiguous grants", "Unknown properties, unpriced dollar limits, user limits without a user attribute, duplicate scopes, non-GUID callers and out-of-range estimation settings are rejected.")]
    public void PolicyValidation_RejectsInvalidDocuments()
    {
        string[] invalid =
        [
            Policy(Scope(CallerA, "*", limits: null)).Replace("\"schema\": 1", "\"schema\": 1, \"extra\": true"),
            Policy(Scope(CallerA, "gpt-4o", limits: "\"dailyUsd\": 5")),
            Policy(Scope(CallerA, "*", limits: null, userLimits: "\"dailyTokens\": 5")),
            Policy(Scope(CallerA, "*", limits: null) + "," + Scope(CallerA, "*", limits: null)),
            Policy(Scope("caller-a", "*", limits: null)),
            Policy(Scope(CallerA, "*", limits: null, operation: "NotAnApi")),
            Policy(Scope(CallerA, "*", limits: null), estimation: "\"estimation\": { \"inputBytesPerToken\": 0.1 },"),
            Policy(Scope(CallerA, "*", limits: null), estimation: "\"estimation\": { \"defaultMaxOutputTokens\": 1000000001 },"),
            Policy(string.Empty),
            "{ \"schema\": 1, \"version\": \"bad version\", \"scopes\": [" + Scope(CallerA, "*", limits: null) + "] }"
        ];

        foreach (var document in invalid)
        {
            Assert.IsFalse(AdmissionPolicy.TryParse(document, out var policy, out var error), document);
            Assert.IsNull(policy);
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }

        Assert.IsTrue(AdmissionPolicy.TryParse(Policy(Scope(CallerA, "*", limits: null, operation: Chat)), out _, out var ok), ok);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Reported usage replaces the reservation exactly once", "A successful response with usage settles the slot to actual tokens; repeated completion or settlement never changes recorded usage.")]
    public async Task Settlement_ReportedUsage_ReplacesReservationOnce()
    {
        var (controller, ledger, events) = Create("enforce", Policy(Scope(CallerA, "gpt-4o", limits: "\"hourlyTokens\": 100000")));
        var result = await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 500)));
        var ticket = result.Ticket!;

        Assert.AreEqual(AdmissionDispatchDecision.Allowed, await controller.PrepareDispatchAsync(ticket, "gpt-4o", false));
        AdmissionController.EndAttempt(ticket, 200, succeeded: true);
        await controller.SettleFromUsageAsync(ticket, Usage(input: 12, output: 30), 200);
        await controller.CompleteAsync(ticket);
        await controller.CompleteAsync(ticket);

        Assert.AreEqual(42, Usage(ledger, CallerA, "gpt-4o").Tokens);
        Assert.IsFalse(await ledger.SettleAsync(ticket.ReservationId, 0, AdmissionSettlementKind.Released));
        Assert.AreEqual(42, Usage(ledger, CallerA, "gpt-4o").Tokens);
        Assert.AreEqual(1, events.Count(e => e["Event"] == "S7P-AdmissionSettlement"));
    }

    [TestMethod]
    [DataRow("observe", false)]
    [DataRow("observe", true)]
    [DataRow("enforce", false)]
    [DataRow("enforce", true)]
    [RegressionTestCase("admission-control", "Pass-through observation does not alter settlement", "Observer-derived counts are exported only after settlement, which must continue using the original processor usage or retain the reservation.")]
    public async Task PassThroughObservation_DoesNotChangeSettlement(string mode, bool processorUsage)
    {
        async Task<long> Run(bool observe)
        {
            var (controller, ledger, _) = Create(mode, Policy(Scope(CallerA, "gpt-4o", limits: "\"hourlyTokens\": 100000")));
            var options = new ProxyConfig {
                TokenomicsEnable = false, ObserveRequestMetadata = true, ObservePassThroughUsage = observe,
                ObservePassThroughModel = observe, EventResponseModelMap = "wire=estimate", EventModelLabels = ["estimate"]
            };
            using var rd = Request(CallerA, Body("gpt-4o", 100));
            rd.EffectiveModel = "gpt-4o";
            rd.OutputStream = new MemoryStream();
            await controller.AdmitAsync(rd);
            await controller.BeforeDispatchAsync(rd);
            controller.EndAttempt(rd, 200, true);
            rd.ObserveMetadata(options, """{"input":"fixture"}"""u8.ToArray());
            if (processorUsage)
            {
                rd.EventData["usage.input_tokens"] = "12";
                rd.EventData["usage.output_tokens"] = "30";
            }

            var worker = CreateSettlementWorker(options, controller);

            using var response = new ProxyData {
                StreamingProcessorName = StreamProcessorFactory.DEFAULT_PROCESSOR,
                BodyResponseMessage = new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"model":"wire","usage":{"input_tokens":11,"output_tokens":4}}""", Encoding.UTF8, "application/json")
                }
            };
            await worker.WriteClientResponseAsync(rd, response);
            Assert.AreEqual(observe ? 11 : processorUsage ? 12 : 0, response.UsageStats!.InputTokens);
            Assert.AreEqual(observe || processorUsage ? "true" : "false", rd.EventData["Usage.Available"]);
            Assert.AreEqual(observe ? "wire" : null, rd.EventData.ExportResponseModel);
            Assert.AreEqual("gpt-4o", rd.EffectiveModel);
            Assert.IsFalse(rd.EventData.ContainsKey("ResponseModel"));
            await controller.CompleteAsync(rd);
            return Usage(ledger, CallerA, "gpt-4o").Tokens;
        }

        var off = await Run(false);
        var on = await Run(true);
        Assert.AreEqual(processorUsage ? 42 : Estimate(Body("gpt-4o", 100), 100), off);
        Assert.AreEqual(off, on);
    }

    [TestMethod]
    [DataRow("observe", "deployment-alias")]
    [DataRow("enforce", "deployment-alias")]
    [DataRow("observe", "claude-sonnet")]
    [DataRow("enforce", "claude-sonnet")]
    [RegressionTestCase("admission-control", "Explicit Messages reporting is isolated from admission", "Native processor fields must settle at the same counts and prices with metadata observation on or off.")]
    public async Task ExplicitMessages_ReportsCacheInclusiveInputOnlyAfterSettlement(string mode, string model)
    {
        async Task<(long Tokens, decimal Usd, long UnpricedTokens)> Run(bool observe)
        {
            var prices = "\"priceUnit\":\"usdPerMillionTokens\",\"prices\":{\"" + model +
                "\":{\"input\":10,\"cachedInput\":1,\"output\":100}},";
            var (controller, ledger, _) = Create(mode, Policy(Scope(CallerA, model, "\"hourlyTokens\":100000"), prices: prices));
            var options = new ProxyConfig { TokenomicsEnable = false, ObserveRequestMetadata = observe };
            using var request = Request(CallerA, Body(model, 100));
            request.EffectiveModel = request.ObservedModel = model;
            request.OutputStream = new MemoryStream();
            await controller.AdmitAsync(request);
            await controller.BeforeDispatchAsync(request);
            controller.EndAttempt(request, 200, true);

            using var response = new ProxyData {
                StreamingProcessorName = "Tokenomics",
                BodyResponseMessage = new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"type":"message","usage":{"input_tokens":25,"cache_read_input_tokens":10,"cache_creation_input_tokens":5,"output_tokens":15}}""",
                        Encoding.UTF8, "application/json")
                }
            };
            await CreateSettlementWorker(options, controller).WriteClientResponseAsync(request, response);
            if (observe)
            {
                Assert.AreEqual(40, response.UsageStats!.InputTokens);
                Assert.AreEqual(10, response.UsageStats.CachedTokens);
                Assert.AreEqual("55", request.EventData["Usage.Total_Tokens"]);
            }
            await controller.CompleteAsync(request);
            return Usage(ledger, CallerA, model);
        }

        var original = await Run(false);
        Assert.AreEqual(model == "deployment-alias" ? 40L : 55L, original.Tokens);
        Assert.AreEqual(model == "deployment-alias" ? 0.00175m : 0.00181m, original.Usd);
        Assert.AreEqual(original, await Run(true));
    }

    private static ProxyWorker CreateSettlementWorker(ProxyConfig options, AdmissionController controller)
    {
        var context = (WorkerContext)RuntimeHelpers.GetUninitializedObject(typeof(WorkerContext));
        typeof(WorkerContext).GetField("<Admission>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, controller);
        typeof(WorkerContext).GetField("<StreamProcessorFactory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(context, new StreamProcessorFactory(NullLogger<StreamProcessorFactory>.Instance));
        var worker = (ProxyWorker)RuntimeHelpers.GetUninitializedObject(typeof(ProxyWorker));
        foreach (var (name, value) in new (string, object)[] {
            ("_wrkCntxt", context), ("_options", options), ("_logger", NullLogger<ProxyRequestHandler>.Instance),
            ("_lifecycleManager", new RequestLifecycleManager(NullLogger<RequestLifecycleManager>.Instance, Options.Create(options))),
            ("_streamFlusher", new StreamFlusher(options)) })
            typeof(ProxyWorker).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(worker, value);
        return worker;
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Undispatched reservations are released", "A request that is admitted but never dispatched, such as an enqueue failure or a cancellation before send, returns its reservation.")]
    public async Task Complete_WithoutDispatch_ReleasesReservation()
    {
        var (controller, ledger, _) = Create("enforce", Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000")));
        using var rd = Request(CallerA, Body("gpt-4o", 100));

        await controller.AdmitAsync(rd);
        Assert.IsTrue(Usage(ledger, CallerA, "*").Tokens > 0);
        await controller.CompleteAsync(rd);

        Assert.AreEqual(0, Usage(ledger, CallerA, "*").Tokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Cancellation after dispatch keeps the charge", "A timeout, transport failure or missing usage after dispatch keeps the full reservation; missing usage is never treated as zero.")]
    public async Task CancellationOrMissingUsageAfterDispatch_RetainsReservation()
    {
        var body = Body("gpt-4o", 100);
        var perRequest = Estimate(body, 100);
        var (controller, ledger, _) = Create("enforce", Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000")));

        var timedOut = (await controller.EvaluateAsync(Input(CallerA, body))).Ticket!;
        await controller.PrepareDispatchAsync(timedOut, "gpt-4o", false);
        AdmissionController.EndAttempt(timedOut, statusCode: null, succeeded: false);
        await controller.CompleteAsync(timedOut);

        var noUsage = (await controller.EvaluateAsync(Input(CallerA, body))).Ticket!;
        await controller.PrepareDispatchAsync(noUsage, "gpt-4o", false);
        AdmissionController.EndAttempt(noUsage, 200, succeeded: true);
        await controller.SettleFromUsageAsync(noUsage, new LLMStats(), 200);
        await controller.CompleteAsync(noUsage);

        Assert.AreEqual(perRequest * 2, Usage(ledger, CallerA, "*").Tokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Declined attempts reuse their slot", "A backend that declines the work (for example 429) frees the slot for the next attempt without a second reservation.")]
    public async Task DeclinedAttempt_ReusesSlotWithoutNewReservation()
    {
        var (controller, ledger, _) = Create("enforce", Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000")));
        var ticket = (await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 100)))).Ticket!;

        await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);
        AdmissionController.EndAttempt(ticket, 429, succeeded: false);
        var retry = await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);

        Assert.IsNull(retry.Reason);
        Assert.AreEqual(1, ticket.SlotCount);
        Assert.AreEqual(1, ledger.ReservationCount);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Paid attempts are bounded and each is reserved", "Each attempt after an uncertain failure reserves a new slot up to maxPaidAttempts; further attempts are refused and retained slots stay charged.")]
    public async Task PaidAttempts_AreReservedAndCapped()
    {
        var body = Body("gpt-4o", 100);
        var perRequest = Estimate(body, 100);
        var policy = Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000"), estimation: "\"estimation\": { \"maxPaidAttempts\": 2 },");
        var (controller, ledger, _) = Create("enforce", policy);
        var ticket = (await controller.EvaluateAsync(Input(CallerA, body))).Ticket!;

        await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);
        AdmissionController.EndAttempt(ticket, 500, succeeded: false);
        var second = await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);
        AdmissionController.EndAttempt(ticket, null, succeeded: false);
        var third = await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);
        await controller.CompleteAsync(ticket);

        Assert.IsNull(second.Reason);
        Assert.AreEqual("paid_attempts_exhausted", third.Reason);
        Assert.IsTrue(third.Refuse);
        Assert.AreEqual(2, ledger.ReservationCount);
        Assert.AreEqual(perRequest * 2, Usage(ledger, CallerA, "*").Tokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Downstream fan-out is reserved at worst case", "Each dispatch reserves downstreamAttemptsPerDispatch attempts; reported usage covers one attempt and the unreported attempts stay charged.")]
    public async Task DownstreamFanout_ReservesWorstCaseAndRetainsUnreportedAttempts()
    {
        var body = Body("gpt-4o", 100);
        var perAttempt = Estimate(body, 100);
        var policy = Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000"), estimation: "\"estimation\": { \"downstreamAttemptsPerDispatch\": 2 },");
        var (controller, ledger, _) = Create("enforce", policy);
        var ticket = (await controller.EvaluateAsync(Input(CallerA, body))).Ticket!;

        Assert.AreEqual(perAttempt * 2, Usage(ledger, CallerA, "*").Tokens);
        await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);
        AdmissionController.EndAttempt(ticket, 200, succeeded: true);
        await controller.SettleFromUsageAsync(ticket, Usage(input: 10, output: 20), 200);
        await controller.CompleteAsync(ticket);

        Assert.AreEqual(30 + perAttempt, Usage(ledger, CallerA, "*").Tokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Worker dispatch re-checks admission state", "A dispatch without admission state (for example after async rehydration) or after the grant is revoked is refused; internal background polls are allowed.")]
    public async Task Dispatch_MissingStateOrRevokedGrant_IsRefused()
    {
        var (controller, _, _) = Create("enforce", Policy(Scope(CallerA, "*", limits: null), version: "v1"));
        var ticket = (await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 10)))).Ticket!;

        var missing = await controller.PrepareDispatchAsync(null, "gpt-4o", isBackgroundCheck: false);
        var poll = await controller.PrepareDispatchAsync(null, "gpt-4o", isBackgroundCheck: true);
        Assert.IsTrue(controller.TryActivatePolicy(Policy(Scope(CallerB, "*", limits: null), version: "v2"), out _));
        var revoked = await controller.PrepareDispatchAsync(ticket, "gpt-4o", false);

        Assert.AreEqual("admission_state_missing", missing.Reason);
        Assert.IsTrue(missing.Refuse);
        Assert.IsNull(poll.Reason);
        Assert.AreEqual("grant_revoked", revoked.Reason);
        Assert.IsTrue(revoked.Refuse);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Model substitution stays inside the reservation", "A worker-side model swap is allowed only when it maps to the same ledger keys and does not cost more than the reserved attempt.")]
    public async Task ModelSubstitution_OnlyWithinReservation()
    {
        var policy = Policy(
            Scope(CallerA, "*", limits: "\"hourlyUsd\": 100"),
            prices: "\"priceUnit\": \"usdPerMillionTokens\", \"prices\": { \"gpt-4o\": { \"input\": 5, \"output\": 15 }, \"gpt-4o-mini\": { \"input\": 1, \"output\": 2 }, \"o1\": { \"input\": 50, \"output\": 200 } },");
        var (controller, _, _) = Create("enforce", policy);

        var cheaper = (await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 100)))).Ticket!;
        var pricier = (await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 100)))).Ticket!;
        var unpriced = (await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 100)))).Ticket!;

        Assert.IsNull((await controller.PrepareDispatchAsync(cheaper, "gpt-4o-mini", false)).Reason);
        Assert.AreEqual("gpt-4o-mini", cheaper.DispatchModel);
        Assert.AreEqual("model_substitution_exceeds_reservation", (await controller.PrepareDispatchAsync(pricier, "o1", false)).Reason);
        Assert.AreEqual("price_unknown", (await controller.PrepareDispatchAsync(unpriced, "unlisted-model", false)).Reason);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Settlement uses the admission-time prices", "A price change or a revoked grant after dispatch never re-prices admitted work; the slot settles at the prices of the policy version that admitted it.")]
    public async Task Settlement_UsesAdmissionPrices_AfterPolicyChange()
    {
        var prices = "\"priceUnit\": \"usdPerMillionTokens\", \"prices\": { \"gpt-4o\": { \"input\": 5, \"output\": 15 } },";
        var repriced = "\"priceUnit\": \"usdPerMillionTokens\", \"prices\": { \"gpt-4o\": { \"input\": 50, \"output\": 150 } },";
        var admitted = Policy(Scope(CallerA, "*", limits: "\"hourlyUsd\": 100"), prices: prices);
        var expectedUsd = (1000 * 5m / 1_000_000m) + (2000 * 15m / 1_000_000m);

        var (repricing, repricingLedger, _) = Create("enforce", admitted);
        var first = (await repricing.EvaluateAsync(Input(CallerA, Body("gpt-4o", 500)))).Ticket!;
        Assert.IsNull((await repricing.PrepareDispatchAsync(first, "gpt-4o", false)).Reason);
        AdmissionController.EndAttempt(first, 200, succeeded: true);
        Assert.IsTrue(repricing.TryActivatePolicy(Policy(Scope(CallerA, "*", limits: "\"hourlyUsd\": 100"), version: "v2", prices: repriced), out _));
        await repricing.SettleFromUsageAsync(first, Usage(input: 1000, output: 2000), 200);
        await repricing.CompleteAsync(first);

        var (revoking, revokingLedger, _) = Create("enforce", admitted);
        var second = (await revoking.EvaluateAsync(Input(CallerA, Body("gpt-4o", 500)))).Ticket!;
        Assert.IsNull((await revoking.PrepareDispatchAsync(second, "gpt-4o", false)).Reason);
        AdmissionController.EndAttempt(second, 200, succeeded: true);
        Assert.IsTrue(revoking.TryActivatePolicy(Policy(Scope(CallerB, "*", limits: "\"hourlyTokens\": 100"), version: "v2"), out _));
        await revoking.SettleFromUsageAsync(second, Usage(input: 1000, output: 2000), 200);
        await revoking.CompleteAsync(second);

        var repricedUsage = Usage(repricingLedger, CallerA, "*");
        var revokedUsage = Usage(revokingLedger, CallerA, "*");
        Assert.AreEqual((expectedUsd, expectedUsd, 3000L), (repricedUsage.Usd, revokedUsage.Usd, revokedUsage.Tokens));
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "A later price never prices an unpriced admission", "Work admitted without a known price stays retained as unpriced tokens even when a later policy version adds a price.")]
    public async Task Settlement_PriceAddedAfterAdmission_StaysUnpricedAndRetained()
    {
        var body = Body("mystery-model", 50);
        var limits = "\"hourlyUsd\": 1";
        var (observer, ledger, _) = Create(
            "observe",
            Policy(Scope(CallerA, "*", limits: limits), prices: "\"priceUnit\": \"usdPerToken\", \"prices\": { \"gpt-4o\": { \"input\": 0.00001, \"output\": 0.0001 } },"));
        var ticket = (await observer.EvaluateAsync(Input(CallerA, body))).Ticket!;
        Assert.IsNull((await observer.PrepareDispatchAsync(ticket, "mystery-model", false)).Reason);
        AdmissionController.EndAttempt(ticket, 200, succeeded: true);
        Assert.IsTrue(observer.TryActivatePolicy(
            Policy(Scope(CallerA, "*", limits: limits), version: "v2", prices: "\"priceUnit\": \"usdPerToken\", \"prices\": { \"mystery-model\": { \"input\": 0.00001, \"output\": 0.0001 } },"),
            out _));
        await observer.SettleFromUsageAsync(ticket, Usage(input: 10, output: 20), 200);
        await observer.CompleteAsync(ticket);

        var usage = Usage(ledger, CallerA, "*");
        Assert.AreEqual((0m, Estimate(body, 50)), (usage.Usd, usage.UnpricedTokens));
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "A slot is charged as the model it was quoted for", "A substituted dispatch settles at the substitute's admission-time price, and a refused later dispatch never changes the model an earlier slot is charged as.")]
    public async Task ModelSubstitution_ChargesTheQuotedModelAtAdmissionPrices()
    {
        var prices = "\"priceUnit\": \"usdPerMillionTokens\", \"prices\": { \"gpt-4o\": { \"input\": 5, \"output\": 15 }, \"gpt-4o-mini\": { \"input\": 1, \"output\": 2 } },";
        var raised = "\"priceUnit\": \"usdPerMillionTokens\", \"prices\": { \"gpt-4o\": { \"input\": 5, \"output\": 15 }, \"gpt-4o-mini\": { \"input\": 100, \"output\": 200 } },";
        var admitted = Policy(Scope(CallerA, "*", limits: "\"hourlyUsd\": 100"), prices: prices);

        var (substituting, substitutingLedger, _) = Create("enforce", admitted);
        var substituted = (await substituting.EvaluateAsync(Input(CallerA, Body("gpt-4o", 500)))).Ticket!;
        Assert.IsNull((await substituting.PrepareDispatchAsync(substituted, "gpt-4o-mini", false)).Reason);
        AdmissionController.EndAttempt(substituted, 200, succeeded: true);
        Assert.IsTrue(substituting.TryActivatePolicy(Policy(Scope(CallerA, "*", limits: "\"hourlyUsd\": 100"), version: "v2", prices: raised), out _));
        await substituting.SettleFromUsageAsync(substituted, Usage(input: 1000, output: 2000), 200);
        await substituting.CompleteAsync(substituted);

        var (refusing, refusingLedger, _) = Create("enforce", admitted);
        var original = (await refusing.EvaluateAsync(Input(CallerA, Body("gpt-4o", 500)))).Ticket!;
        Assert.IsNull((await refusing.PrepareDispatchAsync(original, "gpt-4o", false)).Reason);
        AdmissionController.EndAttempt(original, 200, succeeded: true);
        Assert.AreEqual("paid_attempts_exhausted", (await refusing.PrepareDispatchAsync(original, "gpt-4o-mini", false)).Reason);
        await refusing.SettleFromUsageAsync(original, Usage(input: 1000, output: 2000), 200);
        await refusing.CompleteAsync(original);

        Assert.AreEqual(
            ((1000 * 1m / 1_000_000m) + (2000 * 2m / 1_000_000m), "gpt-4o", (1000 * 5m / 1_000_000m) + (2000 * 15m / 1_000_000m)),
            (Usage(substitutingLedger, CallerA, "*").Usd, original.DispatchModel, Usage(refusingLedger, CallerA, "*").Usd));
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Output bounds are required and capped", "Requests must carry an output bound within the grant; choice counts multiply the bound and invalid bounds are refused.")]
    public async Task OutputBounds_AreRequiredAndCapped()
    {
        var capped = Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000", maxOutputTokens: 200));
        var (controller, _, _) = Create("enforce", capped);

        var missing = await controller.EvaluateAsync(Input(CallerA, "{\"model\":\"gpt-4o\"}"));
        var tooLarge = await controller.EvaluateAsync(Input(CallerA, Body("gpt-4o", 201)));
        var choices = await controller.EvaluateAsync(Input(CallerA, "{\"model\":\"gpt-4o\",\"max_tokens\":80,\"n\":3}"));
        var invalid = await controller.EvaluateAsync(Input(CallerA, "{\"model\":\"gpt-4o\",\"max_tokens\":-5}"));
        var gemini = AdmissionController.ParseBody(Encoding.UTF8.GetBytes("{\"contents\":[],\"generationConfig\":{\"maxOutputTokens\":64,\"candidateCount\":2}}"));
        var defaulted = await Create("enforce", Policy(Scope(CallerA, "*", limits: null), estimation: "\"estimation\": { \"defaultMaxOutputTokens\": 256 },"))
            .Controller.EvaluateAsync(Input(CallerA, "{\"model\":\"gpt-4o\"}"));
        var defaultedChoices = await Create("enforce", Policy(Scope(CallerA, "*", limits: null), estimation: "\"estimation\": { \"defaultMaxOutputTokens\": 256 },"))
            .Controller.EvaluateAsync(Input(CallerA, "{\"model\":\"gpt-4o\",\"n\":3}"));

        Assert.AreEqual("output_bound_required", missing.Reason);
        Assert.AreEqual("output_bound_exceeds_grant", tooLarge.Reason);
        Assert.AreEqual("output_bound_exceeds_grant", choices.Reason);
        Assert.AreEqual("output_bound_invalid", invalid.Reason);
        Assert.AreEqual(128L, gemini.OutputBound);
        Assert.IsFalse(defaulted.Refused);
        Assert.AreEqual(256L, defaulted.Ticket!.EstimatedOutputTokens);
        Assert.AreEqual(768L, defaultedChoices.Ticket!.EstimatedOutputTokens);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Duplicate admission properties are refused", "A body that repeats the model, an output bound or a choice count is refused because backends may read a different value than admission.")]
    public async Task DuplicateProperties_AreRefusedAsAmbiguous()
    {
        var (controller, ledger, _) = Create("enforce", Policy(Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000", maxOutputTokens: 200)));
        string[] bodies =
        [
            "{\"model\":\"gpt-4o\",\"max_tokens\":1,\"max_tokens\":null}",
            "{\"model\":\"gpt-4o\",\"max_tokens\":1,\"max_completion_tokens\":1,\"max_completion_tokens\":5000}",
            "{\"model\":\"gpt-4o\",\"model\":\"gpt-4.1\",\"max_tokens\":1}",
            "{\"model\":\"gpt-4o\",\"max_tokens\":1,\"n\":1,\"n\":64}",
            "{\"model\":\"gpt-4o\",\"generationConfig\":{\"maxOutputTokens\":1},\"generationConfig\":{}}",
            "{\"model\":\"gpt-4o\",\"generationConfig\":{\"maxOutputTokens\":1,\"maxOutputTokens\":null}}"
        ];

        foreach (var body in bodies)
        {
            var result = await controller.EvaluateAsync(Input(CallerA, body));
            Assert.AreEqual("request_ambiguous", result.Reason, body);
            Assert.AreEqual(400, result.StatusCode, body);
        }

        var observed = await Create("observe", Policy(Scope(CallerA, "*", limits: null, maxOutputTokens: 200)))
            .Controller.EvaluateAsync(Input(CallerA, bodies[0]));

        Assert.AreEqual(0, ledger.ReservationCount);
        Assert.IsFalse(observed.Refused);
        Assert.AreEqual("request_ambiguous", observed.Reason);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "Admission events are metadata only", "Admission and settlement events carry decision metadata and never the prompt, the user attribute or credentials.")]
    public async Task Events_ContainMetadataOnly()
    {
        var policy = Policy(
            Scope(CallerA, "*", limits: "\"hourlyTokens\": 100000", userLimits: "\"hourlyTokens\": 100000"),
            userAttribute: "\"userAttribute\": { \"header\": \"X-App-User\" },");
        var (controller, _, events) = Create("enforce", policy);
        using var rd = Request(CallerA, "{\"model\":\"gpt-4o\",\"max_tokens\":10,\"messages\":[{\"role\":\"user\",\"content\":\"secret prompt text\"}]}");
        rd.Headers["X-App-User"] = "alice@example.test";
        rd.Headers["Authorization"] = "Bearer token-value";

        await controller.AdmitAsync(rd);
        await controller.CompleteAsync(rd);

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Event", "Mode", "Ledger", "LedgerDurable", "Route", "Decision", "Reason", "PolicyVersion", "CallerAppId",
            "Model", "DispatchModel", "Operation", "EstimatedTokens", "EstimatedUsd", "Window", "ResetAt", "Slots",
            "SlotsReleased", "SlotsRetained", "SlotsDeclined", "SlotsSettled", "SettlementErrors"
        };
        Assert.AreEqual(2, events.Count);
        foreach (var ev in events)
        {
            CollectionAssert.IsSubsetOf(ev.Keys.ToList(), allowed.ToList());
            Assert.IsFalse(ev.Values.Any(v => v.Contains("secret", StringComparison.Ordinal) ||
                v.Contains("alice", StringComparison.Ordinal) ||
                v.Contains("token-value", StringComparison.Ordinal)));
        }

        Assert.AreEqual("allow", events[0]["Decision"]);
        Assert.AreEqual(CallerA, events[0]["CallerAppId"]);
        Assert.AreEqual(Chat, events[0]["Operation"]);
        Assert.AreEqual(ChatPath, events[0]["Route"]);
    }

    [TestMethod]
    public async Task BudgetRefusalAndRevokedDispatchProjectReservationFactsWithoutLedgerKeys() {
        var (controller, _, events) = Create("enforce", Policy(
            Scope(CallerA, "gpt-4o", limits: "\"hourlyUsd\": 0.01"),
            prices: "\"priceUnit\":\"usdPerMillionTokens\",\"prices\":{\"gpt-4o\":{\"input\":10,\"output\":100}},"));
        var body = Body("gpt-4o", 60);
        using var first = Request(CallerA, body);
        using var second = Request(CallerA, body);
        await controller.AdmitAsync(first);
        await Assert.ThrowsExceptionAsync<ProxyErrorException>(() => controller.AdmitAsync(second));
        Assert.IsTrue(controller.TryActivatePolicy(Policy(Scope(CallerB, "*", null), version: "v2"), out _));
        await Assert.ThrowsExceptionAsync<ProxyErrorException>(() => controller.BeforeDispatchAsync(first));
        await controller.CompleteAsync(first);

        var projected = events.Select(new EventExportPolicy().Project).ToArray();
        Assert.AreEqual(4, projected.Length);
        Assert.AreEqual("budget_exceeded", projected[1]["Reason"]);
        Assert.AreEqual("429", projected[1]["Status"]);
        Assert.AreEqual("hour", projected[1]["Window"]);
        Assert.IsTrue(DateTimeOffset.TryParseExact(projected[1]["ResetAt"], "yyyy-MM-dd'T'HH:mm:ss'Z'",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _));
        Assert.AreEqual((body.Length * 0.00001m + 60 * 0.0001m).ToString("0.########",
            System.Globalization.CultureInfo.InvariantCulture), projected[1]["EstimatedUsd"]);
        Assert.AreEqual("S7P-AdmissionDispatch", projected[2]["Event"]);
        Assert.AreEqual("403", projected[2]["Status"]);
        Assert.AreEqual("grant_revoked", projected[2]["Reason"]);
        Assert.AreEqual("v1", projected[2]["PolicyVersion"]); // Identifies the reservation ticket, not the later policy.
        Assert.AreEqual("1", projected[3]["SlotsReleased"]);
        Assert.IsTrue(projected.All(e => !e.ContainsKey("ReservationId") && !e.ContainsKey("Key") && !e.ContainsKey("Route")));
        first.Populate("", Guid.NewGuid(), "restored", ChatPath, "POST", DateTime.UtcNow, []);
        Assert.IsNull(first.Admission);
        Assert.IsNull(first.ValidatedCallerAppId);
    }

    [TestMethod]
    [RegressionTestCase("admission-control", "In-memory ledger does not survive restart", "The in-memory ledger is not durable: a new process starts with empty usage, which is why enforce mode requires AllowEphemeralLedger to use it.")]
    public async Task InMemoryLedger_RestartStartsEmpty()
    {
        var body = Body("gpt-4o", 60);
        var policy = Policy(Scope(CallerA, "*", limits: $"\"hourlyTokens\": {Estimate(body, 60)}"));
        var (beforeRestart, ledger, _) = Create("enforce", policy);

        Assert.IsFalse(ledger.IsDurable);
        Assert.IsFalse((await beforeRestart.EvaluateAsync(Input(CallerA, body))).Refused);
        Assert.IsTrue((await beforeRestart.EvaluateAsync(Input(CallerA, body))).Refused);

        var afterRestart = Create("enforce", policy).Controller;
        Assert.IsFalse((await afterRestart.EvaluateAsync(Input(CallerA, body))).Refused);
    }

    private static (AdmissionController Controller, InMemoryAdmissionLedger Ledger, List<ProxyEvent> Events) Create(
        string mode,
        string? policy,
        IAdmissionLedger? ledger = null,
        bool allowEphemeral = true)
    {
        var memory = ledger as InMemoryAdmissionLedger ?? new InMemoryAdmissionLedger();
        var options = new ProxyConfig
        {
            AdmissionMode = mode,
            AdmissionPolicy = policy ?? string.Empty,
            AdmissionAllowEphemeralLedger = allowEphemeral
        };
        var events = new List<ProxyEvent>();
        var controller = new AdmissionController(options, ledger ?? memory, NullLogger.Instance, TimeProvider.System)
        {
            EventSink = ev =>
            {
                lock (events)
                {
                    events.Add(ev);
                }
            }
        };
        return (controller, memory, events);
    }

    private static RequestData Request(string? caller, string body)
    {
        var rd = new RequestData
        {
            Path = ChatPath,
            Method = "POST",
            Guid = Guid.NewGuid(),
            ValidatedCallerAppId = caller is null ? null : Guid.Parse(caller),
            BodyBytes = Encoding.UTF8.GetBytes(body)
        };
        rd.MID = rd.Guid.ToString("N");
        if (caller is not null)
        {
            rd.Headers["X-Test-Caller"] = caller;
        }

        return rd;
    }

    private static AdmissionInput Input(string? caller, string body, string? user = null)
    {
        var info = AdmissionController.ParseBody(Encoding.UTF8.GetBytes(body));
        return new AdmissionInput(
            Guid.NewGuid().ToString("D"),
            caller,
            info.Model ?? string.Empty,
            Chat,
            Encoding.UTF8.GetByteCount(body),
            info.OutputBound,
            info.OutputBoundInvalid,
            user,
            Choices: info.Choices,
            Ambiguous: info.Ambiguous);
    }

    private static string Body(string model, int maxTokens) =>
        $"{{\"model\":\"{model}\",\"max_tokens\":{maxTokens}}}";

    private static long Estimate(string body, long outputTokens) =>
        Encoding.UTF8.GetByteCount(body) + outputTokens;

    private static LLMStats Usage(int input, int output) =>
        new() { UsageAvailable = true, InputTokens = input, OutputTokens = output, TotalTokens = input + output };

    private static (long Tokens, decimal Usd, long UnpricedTokens) Usage(InMemoryAdmissionLedger ledger, string caller, string model) =>
        ledger.GetUsage($"app:{caller}|model:{model}|op:*", AdmissionWindow.Hour, DateTime.UtcNow);

    private static string Scope(
        string caller,
        string model,
        string? limits,
        string? userLimits = null,
        string operation = "*",
        long? maxOutputTokens = null)
    {
        var parts = new List<string>
        {
            $"\"caller\": \"{caller}\"",
            $"\"model\": \"{model}\"",
            $"\"operation\": \"{operation}\""
        };
        if (limits is not null)
        {
            parts.Add($"\"limits\": {{ {limits} }}");
        }

        if (userLimits is not null)
        {
            parts.Add($"\"userLimits\": {{ {userLimits} }}");
        }

        if (maxOutputTokens is not null)
        {
            parts.Add($"\"maxOutputTokens\": {maxOutputTokens}");
        }

        return "{ " + string.Join(", ", parts) + " }";
    }

    private static string Policy(
        string scopes,
        string version = "v1",
        string prices = "",
        string estimation = "",
        string userAttribute = "") =>
        $"{{ \"schema\": 1, \"version\": \"{version}\", {prices} {estimation} {userAttribute} \"scopes\": [ {scopes} ] }}";

    private sealed class ThrowingLedger : IAdmissionLedger
    {
        public string Name => "throwing";

        public bool IsDurable => true;

        public Task<AdmissionReserveResult> TryReserveAsync(AdmissionReservationRequest request, CancellationToken cancellationToken = default) =>
            throw new TimeoutException("ledger timeout");

        public Task<bool> SettleAsync(string reservationId, int slot, AdmissionSettlementKind kind, AdmissionAmount? actual = null, CancellationToken cancellationToken = default) =>
            throw new TimeoutException("ledger timeout");
    }
}
