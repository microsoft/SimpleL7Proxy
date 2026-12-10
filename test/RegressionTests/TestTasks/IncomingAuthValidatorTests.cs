using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging.Abstractions;
using Shared.Auth;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Proxy;
using System.Security.Cryptography;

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