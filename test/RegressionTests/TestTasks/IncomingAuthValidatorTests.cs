using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;
using Shared.Auth;
using SimpleL7Proxy.Admission;
using SimpleL7Proxy.Backend;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tests.Helpers;

namespace SimpleL7Proxy.Test;

[TestClass]
public sealed class IncomingAuthValidatorTests : IRegressionTestMetadata
{
    private const string Audience = "api://simple-l7-proxy";
    private const string Issuer = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0";
    private const string AppA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string AppB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    public IReadOnlyDictionary<string, RegressionFeature> RegressionFeatures { get; } =
        new Dictionary<string, RegressionFeature>
        {
            ["inbound-oauth-security"] = new(
                "Security",
                "Inbound OAuth validation",
                "Ensures OAuth mode rejects unsigned or untrusted tokens and cannot silently bypass authentication.")
        };

    [TestMethod]
    [RegressionTestCase("inbound-oauth-security", "OAuth mode enables signed-token validation", "OAuth mode must use HTTPS OIDC metadata, validate issuer and audience, and require RS256 signatures.")]
    public void Parse_OAuth2Mode_ConfiguresSignatureValidation()
    {
        var validator = CreateOAuthValidator();

        Assert.IsTrue(validator.Enabled);
        Assert.IsFalse(validator.ValidateAuthViaKey);
        Assert.IsTrue(validator.ValidateAuthViaOauthHeader);
        Assert.IsTrue(validator.validationParameters.RequireSignedTokens);
        Assert.IsTrue(validator.validationParameters.ValidateIssuerSigningKey);
        Assert.IsNull(validator.validationParameters.SignatureValidator);
        Assert.IsNotNull(validator.validationParameters.ConfigurationManager);
        CollectionAssert.Contains(
            validator.validationParameters.ValidAlgorithms.ToList(),
            SecurityAlgorithms.RsaSha256);
    }

    [TestMethod]
    [RegressionTestCase("inbound-oauth-security", "Disabled OAuth configuration remains disabled", "Setting enabled=false must not activate either the key or OAuth authentication path.")]
    public void Parse_DisabledOAuth2Mode_DoesNotEnableAuthentication()
    {
        var validator = new IncomingAuthValidator();

        validator.Parse($"enabled=false;mode=oauth2;issuer={Issuer};audience={Audience}");

        Assert.IsFalse(validator.ValidateAuthViaKey);
        Assert.IsFalse(validator.ValidateAuthViaOauthHeader);
        Assert.IsNull(validator.validationParameters.ConfigurationManager);
    }

    [TestMethod]
    [RegressionTestCase("inbound-oauth-security", "OAuth cannot disable signatures", "An OAuth configuration that disables signature validation must fail during configuration parsing.")]
    public void Parse_OAuth2WithoutSignatureValidation_Throws()
    {
        var validator = new IncomingAuthValidator();

        Assert.ThrowsException<InvalidOperationException>(() => validator.Parse(
            $"enabled=true;mode=oauth2;issuer={Issuer};audience={Audience};validatesignature=false"));
    }

    [TestMethod]
    [RegressionTestCase("inbound-oauth-security", "Only trusted signatures are accepted", "Token validation must accept a trusted RS256 signature and reject unsigned or attacker-signed tokens.")]
    public async Task ValidateToken_RequiresTrustedSignature()
    {
        var validator = CreateOAuthValidator();
        using var trustedRsa = RSA.Create(2048);
        using var untrustedRsa = RSA.Create(2048);
        var trustedKey = new RsaSecurityKey(trustedRsa) { KeyId = "signing-key" };
        var untrustedKey = new RsaSecurityKey(untrustedRsa) { KeyId = "signing-key" };
        var handler = new JsonWebTokenHandler();
        var validationParameters = validator.validationParameters.Clone();
        validationParameters.ConfigurationManager = null;
        validationParameters.IssuerSigningKey = trustedKey;

        var trustedToken = CreateToken(handler, new SigningCredentials(trustedKey, SecurityAlgorithms.RsaSha256));
        var untrustedToken = CreateToken(handler, new SigningCredentials(untrustedKey, SecurityAlgorithms.RsaSha256));
        var unsignedToken = CreateToken(handler, null);

        var trustedResult = await handler.ValidateTokenAsync(trustedToken, validationParameters);
        var untrustedResult = await handler.ValidateTokenAsync(untrustedToken, validationParameters);
        var unsignedResult = await handler.ValidateTokenAsync(unsignedToken, validationParameters);

        Assert.IsTrue(trustedResult.IsValid);
        Assert.IsFalse(untrustedResult.IsValid);
        Assert.IsFalse(unsignedResult.IsValid);
    }

    [DataTestMethod]
    [DataRow("appid")]
    [DataRow("azp")]
    public async Task SignedCallerIsBoundToSelectedRouteAndNotCatchAll(string claim)
    {
        var validator = CreateOAuthValidator();
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa);
        validator.validationParameters.ConfigurationManager = null;
        validator.validationParameters.IssuerSigningKey = key;
        var handler = new JsonWebTokenHandler();
        var token = CreateToken(handler, new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            new() { [claim] = AppA.ToUpperInvariant() });
        var snapshot = BuildRouting(AppA, AppB);
        using var request = new RequestData { MID = "server-generated", Path = "/a/v1/responses?key=a%2Fb%26c" };
        request.Headers["X-MS-CLIENT-PRINCIPAL-ID"] = AppB;
        request.Headers["x-S7P-ID"] = "client-supplied";
        var auth = await Server.ValidateBearerTokenAsync(token, "", validator, request, NullLogger.Instance);
        Assert.IsTrue(auth.isValid);
        var hosts = snapshot.ResolveAuthorizedHosts(request, true, out var route, out var path);
        Assert.AreEqual("Path_a", route?.Route.Name);
        Assert.AreEqual("Host_member", hosts.Single().Config.ConfigKey);
        Assert.AreEqual("https://gateway.example/a/v1/responses?key=a%2Fb%26c",
            hosts.Single().Config.BuildDestinationUrl(path, true));
        Assert.AreEqual(AppA, request.EventData["ValidatedCallerAppId"]);
        Assert.AreEqual("server-generated", request.EventData["x-S7P-ID"]);
        foreach (var target in new[] { "/A/V1", "/a/v1/", "/a/v1/?q=.." })
        {
            request.Path = target;
            Assert.AreEqual(1, snapshot.ResolveAuthorizedHosts(request, true, out _, out _).Count);
        }
        foreach (var target in new[] { "/b/v1", "/openai", "/a/v11", "/" })
        {
            request.Path = target;
            AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
        }
        Assert.AreEqual("Host1", request.EventData["MatchedRoute"]);

        request.Path = "/a/v1";
        foreach (var invalid in new[] { "", "not-a-token", CreateToken(handler, null, new() { [claim] = AppA }) })
        {
            request.Headers["X-MS-CLIENT-PRINCIPAL-ID"] = AppA;
            Assert.IsFalse((await Server.ValidateBearerTokenAsync(invalid, "", validator, request, NullLogger.Instance)).isValid);
            Assert.IsNull(request.ValidatedCallerAppId);
            AssertDenied(snapshot, request, HttpStatusCode.Unauthorized);
        }
    }

    [DataTestMethod]
    [DataRow("//a/v1")]
    [DataRow("/a/v1//responses")]
    [DataRow("/a/v1/%2fopenai")]
    [DataRow("/a/v1/%252Fopenai")]
    [DataRow("/a/v1/../b/v1")]
    [DataRow("/a/v1/%2e%2E")]
    [DataRow("/a/v1\\responses")]
    public void AmbiguousPathsAreNeverRouted(string path)
    {
        using var request = new RequestData { Path = path, ValidatedCallerAppId = Guid.Parse(AppA) };
        AssertDenied(BuildRouting(AppA, AppB), request, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    public async Task ThreeSignedCallersCanReachOnlyTheirOwnPrefix()
    {
        var routes = new[] {
            (Name: "one", Caller: AppA),
            (Name: "two", Caller: AppB),
            (Name: "three", Caller: "cccccccc-cccc-4ccc-8ccc-cccccccccccc")
        };
        var snapshot = HostCollectionSnapshot.Build([
            new HostConfig("host=https://gateway.example;mode=direct;stripprefix=false", configKey: "Host_member"),
            new HostConfig("host=https://gateway.example;mode=direct;callers=dddddddd-dddd-4ddd-8ddd-dddddddddddd", configKey: "Host1")
        ], routes.Select(route => new PathRouteDefinition("Path_" + route.Name, $"/{route.Name}/v1",
            ["Host_member"], false, callers: route.Caller)), NullLogger.Instance);
        var validator = CreateOAuthValidator();
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa);
        validator.validationParameters.ConfigurationManager = null;
        validator.validationParameters.IssuerSigningKey = key;
        foreach (var caller in routes)
        {
            var token = CreateToken(new(), new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
                new() { ["appid"] = caller.Caller });
            using var request = new RequestData();
            Assert.IsTrue((await Server.ValidateBearerTokenAsync(token, "", validator, request, NullLogger.Instance)).isValid);
            foreach (var target in routes)
            {
                request.Path = $"/{target.Name}/v1/responses?opt=a%2Fb%26c";
                if (target != caller)
                {
                    AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
                    continue;
                }
                var host = snapshot.ResolveAuthorizedHosts(request, true, out var match, out var path).Single();
                Assert.AreEqual("Path_" + target.Name, match?.Route.Name);
                Assert.AreEqual("https://gateway.example" + request.Path, host.Config.BuildDestinationUrl(path, true));
            }
            request.Path = "/openai/v1/responses";
            AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
        }
    }

    [TestMethod]
    public void IndirectRouteRequiresLogicalMemberAndGatewayPermission()
    {
        var snapshot = HostCollectionSnapshot.Build([
            new HostConfig($"host=https://gateway.example;mode=apim;callers={AppA}", configKey: "Host_gateway"),
            new HostConfig($"host=https://logical.example;mode=indirect;via=Host_gateway;callers={AppA}|{AppB}", configKey: "Host_logical"),
            new HostConfig($"host=https://narrow.example;mode=indirect;via=Host_gateway;callers={AppB}", configKey: "Host_narrow")
        ], [
            new PathRouteDefinition("Path_one", "/one", ["Host_logical"], false, callers: AppA + "|" + AppB),
            new PathRouteDefinition("Path_many", "/many", ["Host_logical", "Host_narrow"], false, callers: AppA + "|" + AppB)
        ], NullLogger.Instance);
        using var request = new RequestData { ValidatedCallerAppId = Guid.Parse(AppA), Path = "/one" };
        Assert.AreEqual("Host_gateway", snapshot.ResolveAuthorizedHosts(request, true, out _, out _).Single().Config.ConfigKey);
        request.Path = "/many";
        AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
        request.Path = "/one";
        request.ValidatedCallerAppId = Guid.Parse(AppB);
        AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
    }

    [TestMethod]
    public void StrictModeDeniesUnboundHostAndNamedRouteButLegacyRemainsOpen()
    {
        var snapshot = BuildRouting(null, null);
        Assert.IsFalse(snapshot.HasCallerBindings);
        Assert.IsTrue(ConfigParser.ApplyEnv(new() { ["RequireRouteCallerBinding"] = "true" }, new()).RequireRouteCallerBinding);
        Assert.ThrowsException<FormatException>(() =>
            ConfigParser.ApplyEnv(new() { ["RequireRouteCallerBinding"] = "misspelled" }, new()));
        using var request = new RequestData { ValidatedCallerAppId = Guid.Parse(AppA) };
        foreach (var path in new[] { "/a/v1", "/openai", "/openai/v1/responses" })
        {
            request.Path = path;
            Assert.AreEqual(1, snapshot.ResolveAuthorizedHosts(request, false, out _, out _).Count);
            AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
        }
        request.ValidatedCallerAppId = null;
        var host = SimpleL7Proxy.Backend.Iterators.IteratorFactory.ResolveHosts(snapshot,
            request.Path, Constants.AnyPriority, out var forwardedPath).Single();
        Assert.AreEqual("Host1", host.Config.ConfigKey);
        Assert.AreEqual("https://gateway.example/openai/v1/responses", host.Config.BuildDestinationUrl(forwardedPath));
    }

    [TestMethod]
    public async Task ReloadPublishesCallerAndDestinationTogetherAndRejectsBadBindings()
    {
        TestHostFactory.EnsureInitialized();
        var manager = new HostCollectionManager(NullLogger<HostCollectionManager>.Instance);
        var settings = new Dictionary<string, string> {
            ["Host1"] = $"host=https://catchall.example;mode=direct;callers={AppB}",
            ["Host_member"] = "host=https://old.example;mode=direct",
            ["Path_a"] = $"prefix=/a/v1;hosts=Host_member;callers={AppA}"
        };
        void Reload() => ConfigFactory.RegisterBackends(new(), appConfigSettings: settings, hostCollection: manager);
        Reload();
        var old = manager.Current;
        using var request = new RequestData { Path = "/a/v1", ValidatedCallerAppId = Guid.Parse(AppA) };
        settings["Host_member"] = "host=https://new.example;mode=direct";
        settings["Path_a"] = $"prefix=/a/v1;hosts=Host_member;callers={AppB}";
        Reload();
        var updated = manager.Current;
        Assert.AreEqual("https://old.example", old.ResolveAuthorizedHosts(request, true, out _, out _).Single().Host);
        AssertDenied(updated, request, HttpStatusCode.Forbidden);
        request.ValidatedCallerAppId = Guid.Parse(AppB);
        Assert.AreEqual("https://new.example", updated.ResolveAuthorizedHosts(request, true, out _, out _).Single().Host);

        settings["Path_a"] = $"prefix=/a/v1;hosts=Host_member;callers={AppA}";
        Reload();
        AssertDenied(manager.Current, request, HttpStatusCode.Forbidden);
        updated = manager.Current;
        settings["Host1"] = $"host=https://catchall.example;mode=direct;callers={AppA}";
        Reload();
        Assert.AreNotSame(updated, manager.Current);
        request.Path = "/openai";
        AssertDenied(manager.Current, request, HttpStatusCode.Forbidden);
        var good = manager.Current;
        foreach (var key in new[] { "Path_a", "Host1" })
        {
            var original = settings[key];
            var prefix = original[..original.LastIndexOf("callers=", StringComparison.Ordinal)];
            foreach (var invalid in new[] { "", "*", AppB + "|", AppA.Replace("-", ""), AppA + ";callers=" + AppB })
            {
                settings[key] = prefix + "callers=" + invalid;
                Reload();
                Assert.AreSame(good, manager.Current);
            }
            settings[key] = original;
        }
        await ConfigFactory.ApplyRefreshV2(new(), new(), new(), null, manager, NullLogger.Instance, default);
        Assert.IsNull(manager.Current.MatchRoute("/a/v1"));
    }

    [TestMethod]
    public void FallbackOnlyIncludesAuthorizedPeersAndCannotEscapeToCatchAll()
    {
        var snapshot = HostCollectionSnapshot.Build([
            new HostConfig($"host=https://root.example;mode=direct;callers={AppB}", configKey: "Host1"),
            new HostConfig($"host=https://one.example;mode=direct;path=/a/*;callers={AppA}", configKey: "Host2"),
            new HostConfig($"host=https://two.example;mode=direct;path=/a/*;callers={AppB}|{AppA}", configKey: "Host3"),
            new HostConfig($"host=https://only-a.example;mode=direct;path=/a/private;callers={AppA}", configKey: "Host4")
        ], NullLogger.Instance);
        using var request = new RequestData { Path = "/a/v1", ValidatedCallerAppId = Guid.Parse(AppA) };
        Assert.AreEqual(2, snapshot.ResolveAuthorizedHosts(request, true, out _, out _).Count);
        request.ValidatedCallerAppId = Guid.Parse(AppB);
        Assert.AreEqual("Host3", snapshot.ResolveAuthorizedHosts(request, true, out _, out _).Single().Config.ConfigKey);
        request.Path = "/a/private/responses";
        snapshot.Configs[3].SpinDown();
        AssertDenied(snapshot, request, HttpStatusCode.Forbidden);
    }

    private static HostCollectionSnapshot BuildRouting(string? routeCallers, string? catchAllCallers) =>
        HostCollectionSnapshot.Build([
            new HostConfig("host=https://gateway.example;mode=direct" + (catchAllCallers == null ? "" : ";callers=" + catchAllCallers), configKey: "Host1"),
            new HostConfig("host=https://gateway.example;mode=direct;stripprefix=false", configKey: "Host_member")
        ], [
            new PathRouteDefinition("Path_a", "/a/v1", ["Host_member"], false, callers: routeCallers),
            new PathRouteDefinition("Path_b", "/b/v1", ["Host_member"], false, callers: catchAllCallers)
        ], NullLogger.Instance);

    [DataTestMethod, DoNotParallelize]
    [DataRow("enforce", AppA, "allow", "granted")]
    [DataRow("enforce", AppB, "deny", "no_grant")]
    [DataRow("observe", AppB, "would-deny", "no_grant")]
    [DataRow("off", AppA, null, null)]
    public async Task SignedRouteAdmissionUsesSameIdentityAndExportsOnlyMetadata(string mode, string app, string? decision, string? reason) {
        const string marker = "private-fixture-content";
        var validator = CreateOAuthValidator();
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa);
        validator.validationParameters.ConfigurationManager = null;
        validator.validationParameters.IssuerSigningKey = key;
        var token = CreateToken(new JsonWebTokenHandler(), new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            new() { ["azp"] = app });
        using var rd = new RequestData { MID = Guid.NewGuid().ToString("N"), Path = "/a/v1/chat/completions?q=" + marker,
            Method = "POST", BodyBytes = Encoding.UTF8.GetBytes("""{"model":"catalog","max_tokens":10,"prompt":"private-fixture-content"}""") };
        rd.Headers["X-MS-CLIENT-PRINCIPAL-ID"] = AppA;
        rd.Headers["S7PDEBUG"] = "true";
        rd.EventData["PolicyVersion"] = rd.EventData["MatchedRoute"] = marker;
        Assert.IsTrue((await Server.ValidateBearerTokenAsync(token, "", validator, rd, NullLogger.Instance)).isValid);
        Assert.AreEqual(1, BuildRouting($"{AppA}|{AppB}", null).ResolveAuthorizedHosts(rd, true, out _, out _).Count);
        rd.ApplyDebugPolicy([AppA]);
        Assert.AreEqual(app == AppA, rd.Debug);
        Assert.IsNull(rd.Headers["S7PDEBUG"]);

        var options = new ProxyConfig { AdmissionMode = mode, AdmissionAllowEphemeralLedger = true, EventModelLabels = ["catalog"],
            AdmissionPolicy = JsonSerializer.Serialize(new { schema = 1, version = "v1:fixture",
                scopes = new[] { new { caller = AppA, model = "catalog", limits = new { hourlyTokens = 10000 } } } }) };
        var ledger = new InMemoryAdmissionLedger();
        var controller = new AdmissionController(options, ledger, NullLogger.Instance, TimeProvider.System);
        var wire = new EventExportPrivacyTests.Recorder();
        using var ai = TelemetryConfiguration.CreateDefault();
        ai.TelemetryChannel = wire;
        ai.ConnectionString = $"InstrumentationKey={Guid.NewGuid():D}";
        var previous = (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr);
        ProxyEvent.Initialize(Options.Create(options), wire, telemetryClient: new TelemetryClient(ai));
        ProxyEvent.EventAttr = ProxyEvent.AIAttr = LogTargetAttr.From(["*"]);
        ProxyEvent.ConAttr = new();
        try {
            if (decision == "deny") {
                var denied = await Assert.ThrowsExceptionAsync<ProxyErrorException>(() => controller.AdmitAsync(rd));
                Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            } else {
                await controller.AdmitAsync(rd);
            }
            if (mode == "off") {
                await controller.BeforeDispatchAsync(rd);
                await controller.CompleteAsync(rd);
                Assert.IsNull(rd.Admission);
                Assert.AreEqual(0, ledger.ReservationCount);
                Assert.AreEqual(0, wire.Events.Count + wire.Telemetry.Count);
                Assert.IsFalse(rd.EventData.ContainsKey(AdmissionController.DecisionHeader));
                return;
            }
            using var json = JsonDocument.Parse(wire.Events.Single());
            var data = json.RootElement;
            foreach (var (field, expected) in new Dictionary<string, string?> {
                ["Event"] = "S7P-Admission", ["Mode"] = mode, ["Decision"] = decision, ["Reason"] = reason,
                ["Status"] = decision == "deny" ? "403" : "200", ["PolicyVersion"] = "v1:fixture",
                ["MatchedRoute"] = "Path_a", ["ValidatedCallerAppId"] = app, ["Model"] = "catalog"
            }) {
                Assert.AreEqual(expected, data.GetProperty(field).GetString(), field);
                StringAssert.Contains(wire.Telemetry.Single(), expected!);
            }
            Assert.AreEqual(decision == "allow", rd.Admission is not null);
            Assert.AreEqual(decision == "allow" ? 1 : 0, ledger.ReservationCount);
            if (rd.Admission is not null) {
                Assert.AreEqual("unpriced", data.GetProperty("EstimatedUsd").GetString());
                Assert.AreEqual((rd.BodyBytes!.Value.Length + 10).ToString(), data.GetProperty("EstimatedTokens").GetString());
                await controller.CompleteAsync(rd);
                using var settlement = JsonDocument.Parse(wire.Events[1]);
                Assert.AreEqual("S7P-AdmissionSettlement", settlement.RootElement.GetProperty("Event").GetString());
                Assert.AreEqual("1", settlement.RootElement.GetProperty("SlotsReleased").GetString());
                Assert.AreEqual(data.GetProperty("MID").GetString(), settlement.RootElement.GetProperty("MID").GetString());
            }
            Assert.IsFalse(data.TryGetProperty("Route", out _) || data.TryGetProperty("CallerAppId", out _));
            Assert.IsFalse(wire.Events.Concat(wire.Telemetry).Any(s => s.Contains(marker) || s.Contains(token)));
        } finally {
            (ProxyEvent.AIAttr, ProxyEvent.ConAttr, ProxyEvent.EventAttr) = previous;
            ProxyEvent.Initialize(Options.Create(new ProxyConfig()), new EventExportPrivacyTests.Recorder());
        }
    }

    private static void AssertDenied(HostCollectionSnapshot snapshot, RequestData request, HttpStatusCode status)
    {
        var error = Assert.ThrowsException<ProxyErrorException>(() =>
            snapshot.ResolveAuthorizedHosts(request, true, out _, out _));
        Assert.AreEqual(status, error.StatusCode);
    }

    [DataTestMethod]
    [DataRow(null, AppA, true, false)] // Anonymous or key-only: no validated bearer.
    [DataRow("invalid", AppA, true, false)]
    [DataRow(AppB, AppA, true, false)]
    [DataRow(AppA, "", true, false)]
    [DataRow(AppA, AppA, false, false)]
    [DataRow(AppA, AppA, true, true)]
    public async Task OnlyAnAllowlistedSignedCallerCanTrace(string? tokenCaller, string allowed, bool trace, bool granted) {
        using var request = new RequestData();
        request.Headers["X-MS-CLIENT-PRINCIPAL-ID"] = AppA;
        if (trace) request.Headers["s7pDebug"] = "TrUe";
        request.Headers["s7pDebugStream"] = request.Headers["s7pDebugBody"] = "true";
        request.Headers["X-Trace-Fixture"] = "retained";
        if (tokenCaller != null) {
            using var rsa = RSA.Create(2048);
            var key = new RsaSecurityKey(rsa);
            var validator = CreateOAuthValidator();
            validator.validationParameters.ConfigurationManager = null;
            validator.validationParameters.IssuerSigningKey = key;
            var token = tokenCaller == "invalid" ? "not-a-jwt" : CreateToken(new(),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256), new() { ["azp"] = tokenCaller });
            Assert.AreEqual(tokenCaller != "invalid", (await Server.ValidateBearerTokenAsync(token, "", validator, request, NullLogger.Instance)).isValid);
        }
        var options = ConfigParser.ApplyEnv(new() { ["DebugCallerAppIds"] = allowed.ToUpperInvariant() }, new());
        request.ApplyDebugPolicy(options.DebugCallerAppIds);
        Assert.AreEqual(granted, request.Debug);
        Assert.AreEqual(granted, request.DebugStream);
        using var outgoing = new HttpRequestMessage { Content = new ByteArrayContent([]) };
        ProxyHelperUtils.CopyHeaders(request.Headers, outgoing, true);
        foreach (var name in new[] { "s7pDebug", "S7PDebugStream", "s7pDebugBody" }) {
            Assert.IsNull(request.Headers[name]);
            outgoing.Headers.Add(name, "true");
            outgoing.Content.Headers.Add(name, "true");
        }
        ProxyHelperUtils.FinalizeBackendRequest(outgoing, request, 0, NullLogger.Instance);
        CollectionAssert.AreEquivalent(new[] { "X-Trace-Fixture" }, outgoing.Headers.Select(h => h.Key).ToArray());
        Assert.IsFalse(outgoing.Content.Headers.Any(h => h.Key.StartsWith("s7pdebug", StringComparison.OrdinalIgnoreCase)));
        request.Populate("id", Guid.NewGuid(), "restored", "/", "POST", DateTime.UtcNow, new() { ["S7PDEBUG"] = "true" });
        request.ApplyDebugPolicy(options.DebugCallerAppIds);
        Assert.IsFalse(request.Debug);
        Assert.IsFalse(request.DebugStream);
    }

    [TestMethod]
    public void InvalidDebugCallerListCannotGrantDebug() {
        Assert.ThrowsException<FormatException>(() =>
            ConfigParser.ApplyEnv(new() { ["DebugCallerAppIds"] = $"{AppA},*" }, new()));
    }

    [TestMethod]
    public async Task ListenerHostPreservesWildcardDefaultAndBindsOnlyExplicitLiterals() {
        var defaults = ConfigParser.ApplyEnv(new() { ["ListenerHost"] = " " }, new());
        Assert.AreEqual("http://+:8000/", ProxyConfig.ListenerPrefix(defaults.ListenerHost, defaults.Port));
        Assert.AreEqual("http://[::1]:8000/", ProxyConfig.ListenerPrefix("::1", 8000));
        using (var ipv6 = new HttpListener()) ipv6.Prefixes.Add(ProxyConfig.ListenerPrefix("::1", 8000));
        foreach (var invalid in new[] { "example.invalid", "[::1]", "fe80::1%2", "127.1", "0177.0.0.1", "127.0.0.1:80", "http://127.0.0.1" })
            Assert.ThrowsException<FormatException>(() => ConfigParser.ApplyEnv(new() { ["ListenerHost"] = invalid }, new()), invalid);

        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var loopback = ConfigParser.ApplyEnv(new() { ["ListenerHost"] = "127.0.0.1", ["Port"] = port.ToString() }, new());
        using var listener = new HttpListener();
        listener.Prefixes.Add(ProxyConfig.ListenerPrefix(loopback.ListenerHost, loopback.Port));
        listener.Start();
        var served = Task.Run(async () => {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
            context.Response.Close();
        });
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.GetAsync($"http://127.0.0.1:{port}/")).StatusCode);
        await served.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static IncomingAuthValidator CreateOAuthValidator()
    {
        var validator = new IncomingAuthValidator();
        validator.Parse($"enabled=true;mode=oauth2;header=Authorization;issuer={Issuer};audience={Audience}");
        return validator;
    }

    private static string CreateToken(JsonWebTokenHandler handler, SigningCredentials? signingCredentials, Dictionary<string, object>? claims = null)
    {
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Audience = Audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Issuer = Issuer,
            SigningCredentials = signingCredentials
        });
    }
}