using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shared.Auth;
using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
using SimpleL7Proxy.Test.CircuitBreakerRegression;
using SimpleL7Proxy.Tokenomics;

namespace SimpleL7Proxy.Test;

[TestClass, DoNotParallelize]
public sealed class EventExportPrivacyTests {
    private const string Marker = "forbidden-fixture-marker";

    [TestMethod]
    public void RemotePayloadsContainOnlyTypedMetadataEvenWithLocalDebugRequested() {
        var channel = new Recorder();
        using var configuration = TelemetryConfiguration.CreateDefault();
        configuration.TelemetryInitializers.Add(new OperationCorrelationTelemetryInitializer());
        configuration.TelemetryChannel = channel;
        configuration.ConnectionString = $"InstrumentationKey={Guid.NewGuid():D}";
        var options = new ProxyConfig { LocalEventDebug = true, EventModelLabels = ["approved-model"], CompleteIDstr = "fixture-" };
        var original = (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr);
        ProxyEvent.Initialize(Options.Create(options), channel, telemetryClient: new TelemetryClient(configuration));
        ProxyEvent.EventAttr = ProxyEvent.AIAttr = LogTargetAttr.From(["*"]);
        ProxyEvent.ConAttr = new();
        try {
            using var ambient = new Activity(Marker).AddBaggage("customer", Marker).Start();
            var id = Guid.NewGuid();
            var app = Guid.NewGuid();
            foreach (var type in new[] { EventType.ProxyRequest, EventType.BackendRequest, EventType.Authentication,
                EventType.ProxyRequestRequeued, EventType.Exception, EventType.ServerError, EventType.Tokenomics, EventType.CustomEvent }) {
                var source = new ProxyEvent {
                    Type = type, Method = "POST", Status = HttpStatusCode.TooManyRequests,
                    Uri = new Uri($"https://example.invalid/{Marker}?token={Marker}"),
                    ParentId = Marker, MID = $"fixture-{id:D}_42", ExportRoute = "Path_catalog",
                    ExportCaller = app, ExportSubject = Guid.NewGuid(),
                    Duration = TimeSpan.FromMilliseconds(42), Exception = new InvalidOperationException(Marker),
                    MetricValues = new() { [Marker] = 1 },
                    ["MatchedRoute"] = Marker, ["ValidatedCallerAppId"] = Marker, ["UserAlias"] = Marker,
                    ["CallerFeature"] = Marker, ["ResponseModel"] = Marker, ["x-gw-end-user"] = Marker,
                    ["CallerItemKind"] = Marker, ["CallerItemHandle"] = Marker,
                    ["x-gw-feature"] = Marker, ["x-gw-session"] = Marker,
                    ["MID"] = Marker, ["ParentId"] = Marker, ["Path"] = "/" + Marker, ["Url"] = "?q=" + Marker,
                    ["UserId"] = Marker + "@example.invalid", ["RequestUserAgent"] = Marker,
                    ["Error"] = Marker, ["Message"] = Marker, ["Request-Authorization"] = "Bearer " + Marker,
                    ["Response-Api-Key"] = Marker, ["prompt"] = Marker, ["response"] = Marker, [Marker] = Marker,
                    ["Attempts"] = "2", ["LatencyMs"] = "42.5", ["EffectiveModel"] = "approved-model",
                    ["RequestedModel"] = Marker, ["UsageAvailable"] = "true", ["InputTokens"] = "10",
                    ["CachedTokens"] = "2", ["OutputTokens"] = "3", ["RecordKind"] = "RequestOutcome"
                };
                source.SendEvent();
                var json = channel.Events[^1];
                var wire = channel.Telemetry[^1];
                Assert.IsFalse(json.Contains(Marker) || wire.Contains(Marker), type.ToString());
                using var document = JsonDocument.Parse(json);
                var data = document.RootElement;
                foreach (var (name, value) in new Dictionary<string, string> {
                    ["Type"] = "S7P-" + type, ["Status"] = "429", ["MatchedRoute"] = "Path_catalog",
                    ["ValidatedCallerAppId"] = app.ToString("D"), ["EffectiveModel"] = "approved-model",
                    ["Attempts"] = "2", ["LatencyMs"] = "42.5", ["InputTokens"] = "10", ["OutputTokens"] = "3",
                    ["CachedTokens"] = "2", ["ErrorClass"] = "Throttled"
                }) {
                    Assert.AreEqual(value, data.GetProperty(name).GetString(), name);
                    StringAssert.Contains(wire, value);
                }
                Assert.AreEqual(32, data.GetProperty("MID").GetString()!.Length);
                StringAssert.Contains(wire, data.GetProperty("MID").GetString()!);
                foreach (var name in new[] { "UserAlias", "UserId", "ParentId", "Path", "Url", "RequestedModel", "RequestUserAgent", "Error", "Message" })
                    Assert.IsFalse(data.TryGetProperty(name, out _), name);
            }
            Assert.AreEqual(8, channel.Events.Count);
            Assert.AreEqual(8, channel.Telemetry.Count);
            foreach (var type in new[] { EventType.Metric, EventType.Exception, EventType.Poller, EventType.ProxyRequest }) {
                new ProxyEvent { Type = type, MID = Marker }.SendEvent();
                Assert.IsFalse(channel.Telemetry[^1].Contains(Marker), "Uncorrelated events must not inherit ambient baggage.");
            }
            var console = new ProxyEvent { ["Message"] = Marker, ["Type"] = Marker };
            console.WriteOutput(Marker);
            console.WriteErrorOutput(Marker);
            Assert.AreEqual(14, channel.Events.Count);
            Assert.IsFalse(channel.Events.Any(e => e.Contains(Marker)));

            var summary = new TokenomicsSummaryEvent($"fixture-{id:D}_43", 1, Marker, Marker, "approved-model",
                "approved-model", 2, "CapacityAvailable", TokenActionEnum.Requeue);
            summary.Emit();
            using var decision = JsonDocument.Parse(channel.Events[^1]);
            Assert.AreEqual("Requeue", decision.RootElement.GetProperty("PolicyAction").GetString());
            summary.PrepForExceptionStats(HttpStatusCode.Forbidden, TimeSpan.FromMilliseconds(8), "Policy", false,
                "approved-model", 0, 0, Marker);
            summary.Emit();
            using var outcome = JsonDocument.Parse(channel.Events[^1]);
            Assert.AreEqual("Authorization", outcome.RootElement.GetProperty("ErrorClass").GetString());
            Assert.AreEqual("false", outcome.RootElement.GetProperty("UsageAvailable").GetString());
            Assert.IsFalse(outcome.RootElement.TryGetProperty("InputTokens", out _));
            Assert.AreEqual(decision.RootElement.GetProperty("MID").GetString(), outcome.RootElement.GetProperty("MID").GetString());
            Assert.IsFalse(channel.Telemetry.Any(e => e.Contains(Marker)) || channel.Events.Any(e => e.Contains(Marker)));
        } finally {
            (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr) = original;
            ProxyEvent.Initialize(Options.Create(new ProxyConfig()), new Recorder());
        }
    }

    [TestMethod]
    public void AliasKeyAloneNeverEnablesIdentityExport() {
        using var request = new RequestData { ValidatedCallerAppId = Guid.NewGuid() };
        var source = request.EventData;
        source.ExportCaller = request.ValidatedCallerAppId;
        source.ExportSubject = Guid.NewGuid();
        request.Headers["x-gw-end-user"] = Marker;
        request.Headers["x-gw-feature"] = "approved";
        var defaults = new EventExportPolicy();
        var keyOnly = new EventExportPolicy(new() { EventUserAliasKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });
        var expected = ProxyEvent.ConvertToJson(defaults.Project(source));
        keyOnly.ApplyAttribution(request);
        Assert.AreEqual(expected, ProxyEvent.ConvertToJson(keyOnly.Project(source)));
        source.ExportSubject = null;
        request.IsAppOnly = true;
        keyOnly.ApplyAttribution(request);
        Assert.AreEqual(expected, ProxyEvent.ConvertToJson(keyOnly.Project(source)));
    }

    [TestMethod]
    public async Task OnlyVerifiedClaimsCanSupplyCallerAndAppScopedSubject() {
        var app = Guid.Parse(new string('a', 32));
        var secondApp = Guid.NewGuid();
        var policy = new EventExportPolicy(ConfigParser.ApplyEnv(new() {
            ["EventUserAliasKey"] = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()),
            ["EventUserAliasDelegated"] = "true",
            ["EventEndUserAppIds"] = $"{app:D},{secondApp:D}",
            ["EventFeatureLabels"] = $"{app:D}/reports.v1",
            ["EventItemKinds"] = $"{app:D}/reports.v1/book"
        }, new ProxyConfig()));
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa);
        var validator = new IncomingAuthValidator();
        const string issuer = "https://issuer.example.invalid";
        const string audience = "api://test";
        validator.Parse($"enabled=true;mode=oauth2;header=Authorization;issuer={issuer};audience={audience}");
        validator.validationParameters.ConfigurationManager = null;
        validator.validationParameters.IssuerSigningKey = signingKey;
        var subject = Guid.Parse(new string('c', 32));
        using var request = new RequestData { UserID = "queue-user", Priority = 3, Workload = "ordinary" };
        request.EventData.Type = EventType.ProxyRequest;
        request.EventData.MID = request.EventData.ParentId = Guid.NewGuid().ToString("D");
        var handle = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        request.Headers["x-gw-session"] = "book." + handle;
        request.Headers["x-gw-end-user"] = new string('b', 64);
        request.Headers["x-gw-feature"] = "reports.v1";
        async Task<string?> Alias(Guid caller, object? scope = null, object? type = null, bool withSubject = true, bool expectItem = false) {
            var claims = new Dictionary<string, object> { ["azp"] = caller.ToString("D") };
            if (withSubject) claims["oid"] = subject.ToString("D");
            if (scope != null) claims["scp"] = scope;
            if (type != null) claims["idtyp"] = type;
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
                Claims = claims,
                Issuer = issuer, Audience = audience, Expires = DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
            });
            Assert.IsTrue((await Server.ValidateBearerTokenAsync(token, "", validator, request, NullLogger.Instance)).isValid);
            policy.ApplyAttribution(request);
            var final = policy.Project(request.EventData);
            Assert.AreEqual(expectItem ? handle : null, final.GetValueOrDefault("CallerItemHandle"));
            Assert.AreEqual(expectItem ? "book" : null, final.GetValueOrDefault("CallerItemKind"));
            request.TokenomicsSummary = new TokenomicsSummaryEvent();
            var projected = policy.Project(request.TokenomicsSummary);
            Assert.IsFalse(projected.ContainsKey("CallerItemHandle") || projected.ContainsKey("CallerItemKind"));
            Assert.AreEqual(caller.ToString("D"), projected["ValidatedCallerAppId"]);
            Assert.AreEqual(caller == app ? "reports.v1" : null, projected.GetValueOrDefault("CallerFeature"));
            return projected.GetValueOrDefault("UserAlias");
        }
        const string delegated = "28aecf9961dd30fffe780678baaa434ff1e18f55f1c3e779329f44d6f98ce627";
        const string asserted = "4373543e9bc7c4d90ab0bb2bcfcc020e1a255779a06660a38e2e7ab30e241de7";
        Assert.AreEqual(delegated, await Alias(app, "read write", "user"));
        Assert.AreEqual(delegated, await Alias(app, "read"));
        Assert.AreNotEqual(delegated, await Alias(secondApp, "read"));
        Assert.AreEqual(asserted, await Alias(app, type: "app", expectItem: true));
        Assert.AreEqual(asserted, await Alias(app, withSubject: false, expectItem: true));
        Assert.AreNotEqual(asserted, await Alias(secondApp));
        Assert.IsNull(await Alias(Guid.NewGuid()));
        Assert.IsNull(await Alias(app, "read", withSubject: false));
        Assert.IsNull(await Alias(app, "read", "app"));
        Assert.IsNull(await Alias(app, type: "user"));
        foreach (var invalid in new object[] { "", " ", "a  b", "a\"b", "a\\b", 123, new[] { "read", "write" },
            Array.Empty<string>(), new[] { "app" }, JsonElement.Parse("null") }) {
            Assert.IsNull(await Alias(app, invalid), $"malformed scope: {JsonSerializer.Serialize(invalid)}");
            Assert.IsNull(await Alias(app, type: invalid), $"malformed token type: {JsonSerializer.Serialize(invalid)}");
        }
        Assert.AreEqual(("queue-user", 3, "ordinary", false, false),
            (request.UserID, request.Priority, request.Workload, request.IsPremiumWorkload, request.IsCriticalWorkload));
        Assert.AreEqual(asserted, await Alias(app, expectItem: true));
        request.EventData["ValidatedCallerAppId"] = app.ToString("D");
        request.EventData["UserId"] = subject.ToString("D");
        Assert.IsFalse((await Server.ValidateBearerTokenAsync("", "", validator, request, NullLogger.Instance)).isValid);
        policy.ApplyAttribution(request);
        var denied = policy.Project(request.EventData);
        Assert.IsFalse(denied.ContainsKey("ValidatedCallerAppId") || denied.ContainsKey("UserAlias") || denied.ContainsKey("CallerFeature"));
        Assert.IsFalse(denied.ContainsKey("CallerItemHandle") || denied.ContainsKey("CallerItemKind"));
    }

    [TestMethod]
    public void ItemReference_RequiresOneExactAssertionAndTheSameApprovedRootAtProjection() {
        var app = Guid.NewGuid();
        var other = Guid.NewGuid();
        var options = new ProxyConfig {
            EventFeatureLabels = [$"{app:D}/read", $"{app:D}/search", $"{other:D}/read"],
            EventItemKinds = [$"{app:D}/read/book", $"{other:D}/read/book"]
        };
        var policy = new EventExportPolicy(options);
        using var request = new RequestData { ValidatedCallerAppId = app, IsAppOnly = true };
        var data = request.EventData;
        data.Type = EventType.ProxyRequest;
        data.MID = data.ParentId = Guid.NewGuid().ToString("D");
        data.ExportCaller = app;
        const string handle = "abcd1234abcd1234abcd1234abcd1234";
        const string assertion = "book." + handle;
        data["CallerItemKind"] = "book";
        data["CallerItemHandle"] = handle;
        request.Headers["x-gw-feature"] = "read";
        static void Omitted(ProxyEvent projected) =>
            Assert.IsFalse(projected.ContainsKey("CallerItemHandle") || projected.ContainsKey("CallerItemKind"));

        foreach (var invalid in new[] { "", Marker, handle, "unlisted." + handle, "Book." + handle, "book.." + handle,
            assertion[..^1], assertion + "0", "book." + handle.ToUpperInvariant(), "book." + handle[1..] + "g",
            "book. " + handle, "https://demo.example/" + handle, assertion + "?q=1", assertion + "," + assertion }) {
            request.Headers["x-gw-session"] = invalid;
            policy.ApplyAttribution(request);
            Omitted(policy.Project(data));
        }
        request.Headers["x-gw-session"] = assertion;
        request.Headers.Add("X-GW-Session", assertion);
        policy.ApplyAttribution(request);
        Omitted(policy.Project(data));
        request.Headers["x-gw-session"] = assertion;
        foreach (var feature in new[] { "search", "read,read", "" }) {
            request.Headers["x-gw-feature"] = feature;
            policy.ApplyAttribution(request);
            Omitted(policy.Project(data));
        }
        request.Headers["x-gw-feature"] = "read";
        policy.ApplyAttribution(request);
        request.Headers["x-gw-session"] = Marker;
        Assert.AreEqual(handle, policy.Project(data)["CallerItemHandle"]);
        foreach (var type in new[] { EventType.BackendRequest, EventType.ProxyRequestEnqueued, EventType.ProxyRequestRequeued,
            EventType.ProxyRequestExpired, EventType.ServerError, EventType.CustomEvent })
            Omitted(policy.Project(new ProxyEvent(data) { Type = type }));
        Omitted(policy.Project(new ProxyEvent(data) { ParentId = Guid.NewGuid().ToString("D") }));
        Omitted(policy.Project(new ProxyEvent(data) { ExportCaller = other }));
        var disabled = options.DeepClone();
        disabled.EventItemKinds.Clear();
        Omitted(new EventExportPolicy(disabled).Project(data));
        Assert.AreEqual(handle, new EventExportPolicy(options).Project(data)["CallerItemHandle"]);
        data.Reset();
        data.ExportCaller = app;
        data.MID = data.ParentId = Guid.NewGuid().ToString("D");
        data.Type = EventType.ProxyRequest;
        Omitted(policy.Project(data));
    }

    [TestMethod]
    public void AppAttribution_DropsInvalidOrUnreviewedHeadersAndNeverExportsRawValues() {
        var app = Guid.NewGuid();
        var options = new ProxyConfig {
            EventUserAliasKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            EventEndUserAppIds = [app.ToString("D")], EventFeatureLabels = [$"{app:D}/reports.v1"],
            EventItemKinds = [$"{app:D}/reports.v1/book"], LogAllRequestHeaders = true, LogAllResponseHeaders = true,
            TokenomicsEnable = false, ObserveRequestMetadata = true, ObservePassThroughUsage = true,
            ObservePassThroughModel = true, EventResponseModelMap = $"{Marker}=reviewed-model", EventModelLabels = ["reviewed-model"]
        };
        var policy = new EventExportPolicy(options);
        using var request = new RequestData { ValidatedCallerAppId = app, IsAppOnly = true };
        var data = request.EventData;
        data.Type = EventType.ProxyRequest;
        data.MID = data.ParentId = Guid.NewGuid().ToString("D");
        data.ExportCaller = app;
        data["UserAlias"] = new string('d', 64);
        data["UserId"] = data["x-gw-session"] = data["x-gw-end-user"] = Marker;
        data["CallerFeature"] = "reports.v1";
        request.Headers["x-gw-feature"] = Marker;
        foreach (var value in new[] { "", new string('e', 21), new string('e', 129), Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString("D").ToUpperInvariant(), Guid.NewGuid().ToString("B"), "user@domain.example.invalid",
            Marker + ":id", Marker + "/id", Marker + ".id", Marker + " id", Marker + "," + Marker }) {
            request.Headers["x-gw-end-user"] = value;
            policy.ApplyAttribution(request);
            var projected = policy.Project(data);
            Assert.IsFalse(projected.ContainsKey("UserAlias") || projected.ContainsKey("CallerFeature"));
        }
        request.Headers["x-gw-end-user"] = Marker;
        request.Headers.Add("x-gw-end-user", Marker);
        policy.ApplyAttribution(request);
        Assert.IsFalse(policy.Project(data).ContainsKey("UserAlias"));
        request.Headers.Remove("x-gw-end-user");
        policy.ApplyAttribution(request);
        request.Headers["x-gw-end-user"] = Marker;
        Assert.IsFalse(policy.Project(data).ContainsKey("UserAlias"), "A later profile must not supply attribution.");
        foreach (var value in new[] { "Reports.v1", "-bad", ".bad", new string('a', 49), "unknown", "reports.v1,reports.v1" }) {
            request.Headers["x-gw-feature"] = value;
            policy.ApplyAttribution(request);
            Assert.IsFalse(policy.Project(data).ContainsKey("CallerFeature"));
        }
        var alias = policy.Project(data)["UserAlias"];
        foreach (var length in new[] { 22, 128 }) {
            request.Headers["x-gw-end-user"] = new string('_', length);
            policy.ApplyAttribution(request);
            Assert.AreNotEqual(alias, policy.Project(data)["UserAlias"]);
        }
        request.Headers["x-gw-end-user"] = " " + Marker + " ";
        request.Headers["x-gw-feature"] = "reports.v1";
        var handle = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        request.Headers["x-gw-session"] = "book." + handle;
        policy.ApplyAttribution(request);
        var off = new EventExportPolicy().Project(data);
        Assert.IsFalse(off.ContainsKey("UserAlias") || off.ContainsKey("CallerFeature"));
        data.Status = HttpStatusCode.OK;
        data.ExportResponseModel = Marker;
        request.TokenomicsSummary = new TokenomicsSummaryEvent { Type = EventType.Tokenomics, Method = "POST" };
        request.TokenomicsSummary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.Zero, "", "", 1, 1, null);
        var recorder = new Recorder();
        using var config = TelemetryConfiguration.CreateDefault();
        config.TelemetryChannel = recorder;
        config.ConnectionString = $"InstrumentationKey={Guid.NewGuid():D}";
        var original = (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr);
        ProxyEvent.Initialize(Options.Create(options), recorder, telemetryClient: new TelemetryClient(config));
        ProxyEvent.EventAttr = ProxyEvent.AIAttr = LogTargetAttr.From(["*"]);
        ProxyEvent.ConAttr = new();
        try {
            var builder = new EventDataBuilder(NullLogger<EventDataBuilder>.Instance, Options.Create(options));
            builder.PopulateHeaderEventData(request, new WebHeaderCollection { ["X-GW-Session"] = Marker });
            Assert.IsFalse(data.Keys.Any(key => key.Contains("-x-gw-", StringComparison.OrdinalIgnoreCase)));
            var logger = new CapturingLogger();
            ProxyHelperUtils.LogHeaders([new("X-GW-Session", [Marker]), new("x-gw-end-user", [Marker]),
                new("x-gw-feature", [Marker]), new("X-Keep", ["kept"])], ">", logger);
            StringAssert.Contains(logger.Entries.Single().Text, "kept");
            Assert.IsFalse(logger.Entries.Any(entry => entry.Text.Contains(Marker)));
            foreach (var record in new[] { data, request.TokenomicsSummary, new ProxyEvent(data) { Type = EventType.ServerError },
                new ProxyEvent(data) { Type = EventType.CustomEvent, ExportAdmission = ("S7P-Admission", null) } }) {
                record.SendEvent();
                foreach (var wire in new[] { recorder.Events[^1], recorder.Telemetry[^1] }) {
                    StringAssert.Contains(wire, alias);
                    StringAssert.Contains(wire, "reports.v1");
                    Assert.AreEqual(record == data, wire.Contains(handle));
                    Assert.IsFalse(wire.Contains("book.") || wire.Contains("x-gw-session", StringComparison.OrdinalIgnoreCase));
                    Assert.IsFalse(wire.Contains(Marker) || wire.Contains("ai.user.") || wire.Contains("ai.session."));
                }
            }
            StringAssert.Contains(recorder.Telemetry[1], "POST Tokenomics");
            StringAssert.Contains(recorder.Telemetry[1], "\"HttpMethod\":\"POST\"");
            StringAssert.Contains(recorder.Telemetry[0], "reviewed-model");
            StringAssert.Contains(recorder.Events[0], "reviewed-model");
            request.Headers["x-gw-feature"] = Marker;
            policy.ApplyAttribution(request);
            data.ExportResponseModel = "unmapped-" + Marker;
            data.SendEvent();
            foreach (var wire in new[] { recorder.Events[^1], recorder.Telemetry[^1] }) {
                StringAssert.Contains(wire, alias);
                Assert.IsFalse(wire.Contains(Marker) || wire.Contains("CallerFeature") || wire.Contains("ResponseModel"));
            }
        } finally {
            (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr) = original;
            ProxyEvent.Initialize(Options.Create(new ProxyConfig()), new Recorder());
        }
        data.Reset();
        data.ExportCaller = app;
        Assert.IsFalse(policy.Project(data).ContainsKey("UserAlias") || policy.Project(data).ContainsKey("CallerFeature"));
    }

    [TestMethod]
    public void Attribution_RejectsInvalidConfigurationBeforeExport() {
        var pair = $"{Guid.NewGuid():D}/read";
        foreach (var kind in new[] { "", "1", "Book", "book.other", "a/b", "a*", new string('a', 17) })
            Assert.ThrowsException<FormatException>(() => new EventExportPolicy(new() {
                EventFeatureLabels = [pair], EventItemKinds = [$"{pair}/{kind}"]
            }));
        foreach (var options in new[] {
            new ProxyConfig { EventItemKinds = [$"{pair}/book"] },
            new ProxyConfig { EventFeatureLabels = [pair], EventItemKinds = [$"{pair}/book", $"{pair}/book"] },
            new ProxyConfig { EventUserAliasDelegated = true },
            new ProxyConfig { EventEndUserAppIds = [Guid.NewGuid().ToString("D")] },
            new ProxyConfig { EventEndUserAppIds = ["invalid"], EventUserAliasKey = Convert.ToBase64String(new byte[32]) },
            new ProxyConfig { EventFeatureLabels = ["invalid/reports"] },
            new ProxyConfig { EventFeatureLabels = [$"{Guid.NewGuid():D}/Premium"] },
            new ProxyConfig { EventFeatureLabels = [$"{Guid.NewGuid():D}/{new string('a', 49)}"] }
        }) Assert.ThrowsException<FormatException>(() => new EventExportPolicy(options));
    }

    [TestMethod]
    public void InvalidMetricsLabelsAndCorrelationAreNotReinterpretedAsMetadata() {
        var policy = new EventExportPolicy();
        var source = new ProxyEvent {
            ExportRoute = "name@example.invalid", MID = Marker, Method = Marker, ParentId = Guid.NewGuid().ToString("N"),
            ["UsageAvailable"] = "false", ["InputTokens"] = "0", ["Model"] = "arbitrary-label",
            ["Attempt"] = "-1", ["LatencyMs"] = "Infinity", ["PolicyAction"] = Marker,
            ["DecisionId"] = Marker, ["TimestampUtc"] = Marker, ["OutcomeId"] = Marker
        };
        var result = policy.Project(source);
        foreach (var name in new[] { "MatchedRoute", "MID", "InputTokens", "Model", "Attempt", "LatencyMs", "PolicyAction", "DecisionId", "TimestampUtc", "OutcomeId" })
            Assert.IsFalse(result.ContainsKey(name), name);
        Assert.AreEqual("OTHER", result["Method"]);
        Assert.AreNotEqual(source.ParentId, result["ParentId"]);
        Assert.ThrowsException<FormatException>(() => new EventExportPolicy(new() { EventUserAliasKey = "short" }));
        Assert.ThrowsException<FormatException>(() => new EventExportPolicy(new() { EventModelLabels = ["name@example.invalid"] }));
    }

    [TestMethod]
    public void BackendHealthExportsLabelledRowsOnlyWhenEnabled() {
        HostConfig[] configs = [
            new("host=https://primary.example.test;mode=direct", configKey: "Host1"),
            new("host=https://secondary.example.test;mode=direct", configKey: "Host-secondary.example.test"),
            new("host=https://third.example.test;mode=direct", configKey: $"https://third.example.test/{Marker}"),
            new("host=https://fourth.example.test;mode=direct")
        ];
        string[] baseline = ["Type", "Method", "Status", "Duration", "Ver", "ActiveHostsCount"];

        var off = ExportBackendStatus(new ProxyConfig(), configs, out var offLogger);
        CollectionAssert.AreEquivalent(baseline, off.Keys.ToArray());
        Assert.AreEqual("S7P-Backend", off["Type"]);
        Assert.AreEqual("0", off["ActiveHostsCount"]);
        Assert.IsFalse(offLogger.Entries.Any(entry => entry.Level >= LogLevel.Warning));

        var on = ExportBackendStatus(new ProxyConfig { EventBackendHostLabels = true }, configs, out var logger);
        string[] fields = ["Host", "Status", "Latency", "SuccessRate", "Calls", "Errors"];
        CollectionAssert.AreEquivalent(baseline.Concat(["LoadBalanceMode", "SuccessRate"])
            .Concat(Enumerable.Range(1, 4).SelectMany(row => fields.Select(field => $"{row}-{field}"))).ToArray(), on.Keys.ToArray());
        CollectionAssert.AreEqual(new[] { "Host1", "host-2", "host-3", "host-4" },
            Enumerable.Range(1, 4).Select(row => on[$"{row}-Host"]).ToArray());
        Assert.AreEqual("latency", on["LoadBalanceMode"]);
        Assert.AreEqual("0.8", on["SuccessRate"]);
        for (var row = 1; row <= 4; row++) {
            Assert.AreEqual("Active", on[$"{row}-Status"]);
            Assert.AreEqual("0", on[$"{row}-Latency"]);
            Assert.AreEqual("100", on[$"{row}-SuccessRate"]);
            Assert.AreEqual("0", on[$"{row}-Calls"]);
            Assert.AreEqual("0", on[$"{row}-Errors"]);
        }
        foreach (var value in on.Values)
            Assert.IsFalse(value.Contains("example.test") || value.Contains("://") || value.Contains(Marker), value);
        Assert.AreEqual(2, logger.Entries.Count(entry => entry.Level == LogLevel.Warning), "Each rejected key is logged once, across two reports.");
        foreach (var entry in logger.Entries)
            Assert.IsFalse(entry.Text.Contains("example.test") || entry.Text.Contains(Marker), entry.Text);
    }

    [TestMethod]
    public void BackendHealthProjectionRequiresALabelPerRowAndIgnoresLabelsWhenDisabled() {
        var source = new ProxyEvent {
            Type = EventType.Backend, ["ActiveHostsCount"] = "2", ["LoadBalanceMode"] = Marker, ["SuccessRate"] = "80",
            ["1-Label"] = "Host1", ["1-Host"] = $"Direct backend | No Auth | https://{Marker}.example.test", ["1-Status"] = "✓ Active",
            ["1-Latency"] = "12.5", ["1-SuccessRate"] = "99.5", ["1-Calls"] = "3", ["1-Errors"] = "1", ["1-Average"] = "4",
            ["2-Label"] = $"https://{Marker}.example.test/", ["2-Host"] = Marker, ["2-Status"] = "✗ Below threshold", ["2-Calls"] = "1",
            ["3-Label"] = "Host3", ["3-Status"] = Marker, ["3-Latency"] = "NaN", ["3-SuccessRate"] = "101", ["3-Calls"] = "-1", ["3-Errors"] = "1.5",
            ["4-Status"] = "✓ Active", ["01-Label"] = "Host9", ["01-Status"] = "✓ Active"
        };
        var expected = new Dictionary<string, string> {
            ["Type"] = "S7P-Backend", ["Method"] = "GET", ["Status"] = "0", ["Duration"] = "0", ["Ver"] = Constants.VERSION,
            ["ActiveHostsCount"] = "2", ["1-Host"] = "Host1", ["1-Status"] = "Active", ["1-Latency"] = "12.5",
            ["1-SuccessRate"] = "99.5", ["1-Calls"] = "3", ["1-Errors"] = "1", ["3-Host"] = "Host3"
        };
        var enabled = new EventExportPolicy(new() { EventBackendHostLabels = true });
        CollectionAssert.AreEquivalent(expected.ToArray(), enabled.Project(source).ToArray());

        var withoutLabels = new ProxyEvent(source);
        foreach (var key in source.Keys.Where(key => key.EndsWith("-Label", StringComparison.Ordinal)))
            withoutLabels.TryRemove(key, out _);
        var disabled = new EventExportPolicy(new ProxyConfig()).Project(source);
        CollectionAssert.AreEquivalent(new EventExportPolicy(new ProxyConfig()).Project(withoutLabels).ToArray(), disabled.ToArray());
        CollectionAssert.AreEquivalent(new[] { "Type", "Method", "Status", "Duration", "Ver", "ActiveHostsCount" }, disabled.Keys.ToArray());

        var request = enabled.Project(new ProxyEvent(source) { Type = EventType.ProxyRequest });
        Assert.IsFalse(request.Keys.Any(key => key.StartsWith("1-", StringComparison.Ordinal) || key == "LoadBalanceMode"));
    }

    [TestMethod]
    public void AdmissionDimensionsRequireProducerProvenanceAndBoundedValues() {
        var policy = new EventExportPolicy();
        var fake = new ProxyEvent { Type = EventType.CustomEvent,
            ["Event"] = "S7P-Admission", ["Decision"] = "allow", ["Reason"] = "granted",
            ["PolicyVersion"] = "forged-version", ["Slots"] = "1" };
        var plain = policy.Project(fake);
        foreach (var key in fake.Keys) Assert.IsFalse(plain.ContainsKey(key), key);

        var admission = new ProxyEvent { Type = EventType.CustomEvent, ExportAdmission = ("S7P-Admission", "v2:canary"),
            ["Event"] = "S7P-AdmissionSettlement", ["CallerAppId"] = Guid.NewGuid().ToString("D"),
            ["PolicyVersion"] = "forged-version", ["Decision"] = "granted", ["Reason"] = Marker,
            ["Ledger"] = Marker, ["Operation"] = Marker, ["EstimatedUsd"] = "-1", ["EstimatedTokens"] = "-1",
            ["Window"] = Marker, ["ResetAt"] = Marker, ["Slots"] = "1" };
        var projected = policy.Project(admission);
        Assert.AreEqual("v2:canary", projected["PolicyVersion"]);
        Assert.AreEqual("S7P-Admission", projected["Event"]);
        foreach (var key in admission.Keys.Except(["Event", "PolicyVersion"])) Assert.IsFalse(projected.ContainsKey(key), key);
        Assert.IsFalse(projected.ContainsKey("ValidatedCallerAppId"));

        var settlement = policy.Project(new ProxyEvent { Type = EventType.CustomEvent,
            ExportAdmission = ("S7P-AdmissionSettlement", "name@example.invalid"), ["Slots"] = "11", ["SlotsReleased"] = "1" });
        Assert.IsFalse(settlement.ContainsKey("PolicyVersion") || settlement.ContainsKey("Slots"));
        Assert.AreEqual("1", settlement["SlotsReleased"]);
    }

    [TestMethod]
    public void RequestLogsCarryOnlyOpaqueMetadataAndExceptionType() {
        var options = new ProxyConfig { CompleteIDstr = "fixture-", TokenomicsEnable = true, EventModelLabels = ["approved-model"] };
        ProxyEvent.Initialize(Options.Create(options), new Recorder());
        try {
            var logger = new CapturingLogger();
            using var request = new RequestData {
                Guid = Guid.NewGuid(), MID = $"fixture-{Guid.NewGuid():D}_7", UserID = Marker + "@example.invalid",
                Path = $"/{Marker}?q={Marker}", FullURL = $"https://example.invalid/{Marker}?token={Marker}", EffectiveModel = Marker
            };
            request.EventData.ExportRoute = "Path_catalog";
            var error = new InvalidOperationException(Marker, new IOException(Marker));
            using var response = new ProxyData { FullURL = request.FullURL, StreamingProcessorName = "DefaultStream" };

            ProxyHelperUtils.LogRequestIssue(logger, LogLevel.Critical, "[ProxyToBackEnd] Unable to read request body", request, error);
            ProxyRequestHandler.LogRequestCompleted(logger, options, request, response, 200);
            request.EffectiveModel = "approved-model";
            ProxyRequestHandler.LogRequestCompleted(logger, options, request, response, 200);
            request.EventData.ExportRoute = Marker + "@example.invalid";
            ProxyHelperUtils.LogRequestIssue(logger, LogLevel.Information, "Client closed connection", request, error);
            using var proxyError = new ProxyErrorException(ProxyErrorException.ErrorType.UnknownProfile, HttpStatusCode.Forbidden,
                "User profile not found: " + Marker);
            ProxyHelperUtils.LogRequestIssue(logger, LogLevel.Warning, "Proxy error", request, proxyError);

            CollectionAssert.AreEqual(new[] { LogLevel.Critical, LogLevel.Critical, LogLevel.Critical, LogLevel.Information, LogLevel.Warning },
                logger.Entries.Select(entry => entry.Level).ToArray());
            var mid = new EventExportPolicy(options).Project(new ProxyEvent { MID = request.MID })["MID"];
            foreach (var entry in logger.Entries) {
                Assert.IsNull(entry.Exception);
                Assert.IsFalse(entry.Text.Contains(Marker), entry.Text);
                StringAssert.Contains(entry.Text, request.Guid.ToString());
                StringAssert.Contains(entry.Text, "MID: " + mid);
            }
            StringAssert.Contains(logger.Entries[0].Text, "Route: Path_catalog, ErrorType: InvalidOperationException");
            StringAssert.Contains(logger.Entries[1].Text, "Stat: 200, Type: Sync, Model: N/A Proc: DefaultStream");
            StringAssert.Contains(logger.Entries[1].Text, "Route: Path_catalog");
            StringAssert.Contains(logger.Entries[2].Text, "Model: approved-model");
            StringAssert.Contains(logger.Entries[3].Text, "Route: (null)");
            StringAssert.Contains(logger.Entries[4].Text, "ErrorType: ProxyErrorException.UnknownProfile");
        } finally {
            ProxyEvent.Initialize(Options.Create(new ProxyConfig()), new Recorder());
        }
    }

    // Drives one backend-health report through the real producer and export projection; it runs twice so log-once is observable.
    private static Dictionary<string, string> ExportBackendStatus(ProxyConfig options, HostConfig[] configs, out MonitorLogger logger) {
        using var client = new HttpClient();
        using var cancellation = new CancellationTokenSource();
        options.Client = client;
        var recorder = new Recorder();
        var original = (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr);
        ProxyEvent.Initialize(Options.Create(options), recorder);
        ProxyEvent.EventAttr = LogTargetAttr.From(["*"]);
        ProxyEvent.AIAttr = new();
        ProxyEvent.ConAttr = new();
        try {
            var hosts = configs.Select(config => (BaseHostHealth)new NonProbeableHostHealth(config, NullLogger.Instance)).ToList();
            logger = new MonitorLogger();
            var monitor = new EndpointMonitorService(Options.Create(options), new StubCircuitBreaker(0),
                new FixedHosts(HostCollectionSnapshot.BuildFromHosts(hosts, 1)), new Lifetime(), recorder, cancellation, logger,
                new ReadinessRegistry(Options.Create(options), NullLogger<ReadinessRegistry>.Instance));
            monitor.DisplayHostStatus();
            monitor.DisplayHostStatus();
            Assert.AreEqual(2, recorder.Events.Count);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(recorder.Events[^1])!;
        } finally {
            (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr) = original;
            ProxyEvent.Initialize(Options.Create(new ProxyConfig()), new Recorder());
        }
    }

    private sealed class MonitorLogger : ILogger<EndpointMonitorService> {
        internal List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join("|", pairs.Select(pair => $"{pair.Key}={pair.Value}")) : "";
            Entries.Add((logLevel, formatter(state, exception) + "\n" + values));
        }
    }

    private sealed class FixedHosts(HostCollectionSnapshot snapshot) : IHostHealthCollection {
        public HostCollectionSnapshot Current => snapshot;
        public void StageHost(HostConfig config) => throw new NotSupportedException();
        public void LoadFromConfig(IEnumerable<HostConfig> hostConfigs) => throw new NotSupportedException();
        public void ReplaceConfiguration(IEnumerable<HostConfig> hostConfigs, IEnumerable<PathRouteDefinition> routeDefinitions) =>
            throw new NotSupportedException();
        public void Activate() => throw new NotSupportedException();
        public BaseHostHealth AddHost(HostConfig config) => throw new NotSupportedException();
        public bool RemoveHost(Guid hostId) => throw new NotSupportedException();
        public bool UpdateHost(Guid hostId, Action<HostConfig> mutate) => throw new NotSupportedException();
    }

    private sealed class Lifetime : IHostApplicationLifetime {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    // Records the rendered message, every structured value and the Exception argument passed to the logger.
    private sealed class CapturingLogger : ILogger {
        internal List<(LogLevel Level, string Text, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join("|", pairs.Select(pair => $"{pair.Key}={pair.Value}")) : "";
            Entries.Add((logLevel, formatter(state, exception) + "\n" + values, exception));
        }
    }

    internal sealed class Recorder : IEventClient, ITelemetryChannel {
        internal List<string> Events { get; } = [];
        internal List<string> Telemetry { get; } = [];
        public void SendData(string? value) => Events.Add(value!);
        public void Send(ITelemetry item) => Telemetry.Add(Encoding.UTF8.GetString(
            Microsoft.ApplicationInsights.Extensibility.Implementation.JsonSerializer.Serialize([item], false)));
        public int Count => Events.Count;
        public int FlushedLastMinute => 0;
        public string ClientType => "test";
        public bool IsHealthy() => true;
        public void BeginShutdown() { }
        public Task StopTimerAsync() => Task.CompletedTask;
        public bool? DeveloperMode { get; set; }
        public string EndpointAddress { get; set; } = "";
        public void Flush() { }
        public void Dispose() { }
    }
}
