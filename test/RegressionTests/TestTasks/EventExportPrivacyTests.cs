using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Shared.Auth;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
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
    public async Task OnlyVerifiedClaimsCanSupplyCallerAndAppScopedSubject() {
        var policy = new EventExportPolicy(new() { EventUserAliasKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });
        using var rsa = RSA.Create(2048);
        var signingKey = new RsaSecurityKey(rsa);
        var validator = new IncomingAuthValidator();
        const string issuer = "https://issuer.example.invalid";
        const string audience = "api://test";
        validator.Parse($"enabled=true;mode=oauth2;header=Authorization;issuer={issuer};audience={audience}");
        validator.validationParameters.ConfigurationManager = null;
        validator.validationParameters.IssuerSigningKey = signingKey;
        var subject = Guid.NewGuid();
        using var request = new RequestData();
        async Task<string> Alias(Guid app) {
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
                Claims = new Dictionary<string, object> { ["azp"] = app.ToString("D"), ["oid"] = subject.ToString("D") },
                Issuer = issuer, Audience = audience, Expires = DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
            });
            Assert.IsTrue((await Server.ValidateBearerTokenAsync(token, "", validator, request, NullLogger.Instance)).isValid);
            request.TokenomicsSummary = new TokenomicsSummaryEvent();
            var projected = policy.Project(request.TokenomicsSummary);
            Assert.AreEqual(app.ToString("D"), projected["ValidatedCallerAppId"]);
            return projected["UserAlias"];
        }
        var firstApp = Guid.NewGuid();
        var first = await Alias(firstApp);
        Assert.AreEqual(64, first.Length);
        Assert.AreEqual(first, await Alias(firstApp));
        Assert.AreNotEqual(first, await Alias(Guid.NewGuid()));
        request.EventData["ValidatedCallerAppId"] = firstApp.ToString("D");
        request.EventData["UserId"] = subject.ToString("D");
        Assert.IsFalse((await Server.ValidateBearerTokenAsync("", "", validator, request, NullLogger.Instance)).isValid);
        var denied = policy.Project(request.EventData);
        Assert.IsFalse(denied.ContainsKey("ValidatedCallerAppId") || denied.ContainsKey("UserAlias"));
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
