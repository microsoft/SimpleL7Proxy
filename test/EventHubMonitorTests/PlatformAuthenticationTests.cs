using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CompanionApp.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace EventHubMonitorTests;

/// <summary>Validates the Platform provider's trust of Easy Auth principal headers and its absent-header behavior.</summary>
[TestClass]
public sealed class PlatformAuthenticationTests {
    [TestMethod]
    public void Principal_IsBuiltFromEasyAuthHeader() {
        var headers = new HeaderDictionary {
            [PlatformAuthenticationHandler.PrincipalHeader] = Encode(new {
                auth_typ = "aad",
                name_typ = "name",
                role_typ = "roles",
                claims = new[] {
                    new { typ = "name", val = "alice@contoso.com" },
                    new { typ = "roles", val = "Companion.Operator" },
                    new { typ = "http://schemas.microsoft.com/identity/claims/objectidentifier", val = "00000000-0000-0000-0000-00000000000a" }
                }
            }),
            [PlatformAuthenticationHandler.PrincipalIdHeader] = "00000000-0000-0000-0000-00000000000a",
            [PlatformAuthenticationHandler.PrincipalNameHeader] = "ignored-when-claims-name-exists@contoso.com"
        };

        var result = PlatformAuthenticationHandler.Authenticate(headers, PlatformAuthenticationHandler.SchemeName);

        Assert.IsTrue(result.Succeeded);
        var user = result.Principal!;
        Assert.IsTrue(user.Identity!.IsAuthenticated);
        Assert.AreEqual("alice@contoso.com", user.Identity.Name);
        Assert.IsTrue(user.IsInRole("Companion.Operator"));
        Assert.AreEqual("00000000-0000-0000-0000-00000000000a", user.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.AreEqual("aad", user.FindFirstValue(PlatformAuthenticationHandler.IdentityProviderClaimType));
        Assert.AreEqual("Entra ID", PlatformAuthenticationHandler.DescribeIdentityProvider("aad"));
        Assert.AreEqual(PlatformAuthenticationHandler.SchemeName, result.Ticket!.AuthenticationScheme);
    }

    [TestMethod]
    public void NameAndIdHeaders_AreEnoughWithoutThePrincipalJson() {
        var result = PlatformAuthenticationHandler.Authenticate(new HeaderDictionary {
            [PlatformAuthenticationHandler.PrincipalIdHeader] = "00000000-0000-0000-0000-00000000000b",
            [PlatformAuthenticationHandler.PrincipalNameHeader] = "bob@fabrikam.com",
            [PlatformAuthenticationHandler.PrincipalIdentityProviderHeader] = "github"
        }, PlatformAuthenticationHandler.SchemeName);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("bob@fabrikam.com", result.Principal!.Identity!.Name);
        Assert.AreEqual("GitHub", PlatformAuthenticationHandler.DescribeIdentityProvider(
            result.Principal.FindFirstValue(PlatformAuthenticationHandler.IdentityProviderClaimType)));
    }

    [TestMethod]
    public void AbsentHeaders_AreNeverAnAuthenticatedUser() {
        var absent = PlatformAuthenticationHandler.Authenticate(new HeaderDictionary(), PlatformAuthenticationHandler.SchemeName);
        Assert.IsTrue(absent.None);
        Assert.IsFalse(absent.Succeeded);

        var nameOnly = PlatformAuthenticationHandler.Authenticate(new HeaderDictionary {
            [PlatformAuthenticationHandler.PrincipalNameHeader] = "mallory@contoso.com"
        }, PlatformAuthenticationHandler.SchemeName);
        Assert.IsTrue(nameOnly.None, "A display name without the principal or its ID does not identify a user.");

        foreach (var invalid in new[] { "not base64!", Convert.ToBase64String(Encoding.UTF8.GetBytes("[1, 2]")),
                     Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"claims\":[]}")) }) {
            var result = PlatformAuthenticationHandler.Authenticate(new HeaderDictionary {
                [PlatformAuthenticationHandler.PrincipalHeader] = invalid
            }, PlatformAuthenticationHandler.SchemeName);
            Assert.IsFalse(result.Succeeded, invalid);
            Assert.IsNotNull(result.Failure, invalid);
        }
    }

    [TestMethod]
    public async Task Scheme_ChallengesWith401WhenHeadersAreMissing() {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddAuthentication(PlatformAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, PlatformAuthenticationHandler>(PlatformAuthenticationHandler.SchemeName, _ => { })
            .Services.BuildServiceProvider();

        using var anonymousScope = services.CreateScope();
        var anonymous = new DefaultHttpContext { RequestServices = anonymousScope.ServiceProvider };
        var anonymousResult = await anonymous.AuthenticateAsync();
        Assert.IsFalse(anonymousResult.Succeeded);
        await anonymous.ChallengeAsync();
        Assert.AreEqual(StatusCodes.Status401Unauthorized, anonymous.Response.StatusCode);

        using var signedInScope = services.CreateScope();
        var signedIn = new DefaultHttpContext { RequestServices = signedInScope.ServiceProvider };
        signedIn.Request.Headers[PlatformAuthenticationHandler.PrincipalIdHeader] = "00000000-0000-0000-0000-00000000000c";
        signedIn.Request.Headers[PlatformAuthenticationHandler.PrincipalNameHeader] = "carol@contoso.com";
        var signedInResult = await signedIn.AuthenticateAsync();
        Assert.IsTrue(signedInResult.Succeeded, signedInResult.Failure?.ToString() ?? (signedInResult.None ? "no result" : "not succeeded"));
        Assert.AreEqual("carol@contoso.com", signedInResult.Principal!.Identity!.Name);
    }

    private static string Encode(object principal) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(principal)));
}
