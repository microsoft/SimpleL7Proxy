using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace CompanionApp.Authentication;

/// <summary>
/// Trusts the signed-in principal that Azure Container Apps or App Service authentication ("Easy Auth") injects into
/// <c>X-MS-CLIENT-PRINCIPAL*</c> request headers. The platform removes client-supplied copies of these headers, so this
/// scheme is safe only when every request reaches the app through platform authentication on the main HTTP ingress.
/// A request without the headers is unauthenticated and is challenged with HTTP 401.
/// </summary>
public sealed class PlatformAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>Authentication scheme and <c>CompanionApp:Authentication:Provider</c> value for platform authentication.</summary>
    public const string SchemeName = "Platform";

    /// <summary>Base64-encoded JSON principal: <c>auth_typ</c>, <c>claims</c> (<c>typ</c>/<c>val</c>), <c>name_typ</c>, <c>role_typ</c>.</summary>
    public const string PrincipalHeader = "X-MS-CLIENT-PRINCIPAL";

    public const string PrincipalIdHeader = "X-MS-CLIENT-PRINCIPAL-ID";

    public const string PrincipalNameHeader = "X-MS-CLIENT-PRINCIPAL-NAME";

    public const string PrincipalIdentityProviderHeader = "X-MS-CLIENT-PRINCIPAL-IDP";

    /// <summary>Claim that records the platform identity provider, such as <c>aad</c>.</summary>
    public const string IdentityProviderClaimType = "http://schemas.microsoft.com/identity/claims/identityprovider";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result = Authenticate(Request.Headers, Scheme.Name);
        if (result.Failure is { } failure)
        {
            Logger.LogWarning("Platform authentication rejected the request: {Reason}", failure.Message);
        }

        return Task.FromResult(result);
    }

    /// <summary>
    /// Builds the principal from platform headers. Returns <see cref="AuthenticateResult.NoResult"/> when neither the
    /// principal nor its ID is present, so a missing header is never treated as a signed-in user.
    /// </summary>
    public static AuthenticateResult Authenticate(IHeaderDictionary headers, string scheme)
    {
        var encodedPrincipal = headers[PrincipalHeader].ToString().Trim();
        var principalId = headers[PrincipalIdHeader].ToString().Trim();
        var principalName = headers[PrincipalNameHeader].ToString().Trim();
        var identityProvider = headers[PrincipalIdentityProviderHeader].ToString().Trim();
        if (encodedPrincipal.Length == 0 && principalId.Length == 0)
        {
            return AuthenticateResult.NoResult();
        }

        var claims = new List<Claim>();
        string? authenticationType = null;
        string? nameType = null;
        string? roleType = null;
        if (encodedPrincipal.Length > 0)
        {
            try
            {
                using var document = JsonDocument.Parse(Convert.FromBase64String(encodedPrincipal));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return AuthenticateResult.Fail($"{PrincipalHeader} must contain a JSON object.");
                }

                authenticationType = ReadString(root, "auth_typ");
                nameType = ReadString(root, "name_typ");
                roleType = ReadString(root, "role_typ");
                if (root.TryGetProperty("claims", out var claimArray) && claimArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in claimArray.EnumerateArray())
                    {
                        if (entry.ValueKind == JsonValueKind.Object
                            && ReadString(entry, "typ") is { } type
                            && ReadString(entry, "val") is { } value)
                        {
                            claims.Add(new Claim(type, value));
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is FormatException or JsonException)
            {
                return AuthenticateResult.Fail($"{PrincipalHeader} is not Base64-encoded JSON.");
            }
        }

        nameType ??= ClaimTypes.Name;
        roleType ??= ClaimTypes.Role;
        if (principalName.Length > 0 && !claims.Any(claim => claim.Type == nameType))
        {
            claims.Add(new Claim(nameType, principalName));
        }

        if (principalId.Length > 0 && !claims.Any(claim => claim.Type == ClaimTypes.NameIdentifier))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, principalId));
        }

        var provider = identityProvider.Length > 0 ? identityProvider : authenticationType;
        if (!string.IsNullOrWhiteSpace(provider))
        {
            claims.Add(new Claim(IdentityProviderClaimType, provider));
        }

        if (claims.Count == 0)
        {
            return AuthenticateResult.Fail("The platform principal contains no claims.");
        }

        var identity = new ClaimsIdentity(claims, string.IsNullOrWhiteSpace(provider) ? scheme : provider, nameType, roleType);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), scheme));
    }

    /// <summary>Display name for a platform identity provider value, for example <c>aad</c> becomes "Entra ID".</summary>
    public static string DescribeIdentityProvider(string? provider)
    {
        var value = provider?.Trim() ?? string.Empty;
        return value.ToLowerInvariant() switch
        {
            "" => "unknown provider",
            "aad" or "azureactivedirectory" or "entra" => "Entra ID",
            "github" => "GitHub",
            "google" => "Google",
            "facebook" => "Facebook",
            "twitter" or "x" => "X",
            "apple" => "Apple",
            _ => value
        };
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
