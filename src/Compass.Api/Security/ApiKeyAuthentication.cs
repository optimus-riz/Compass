using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Compass.Api.Configuration;
using Compass.Api.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Compass.Api.Security;

public static class Roles
{
    /// <summary>A customer (Participant) calling with its API key in X-Api-Key.</summary>
    public const string Customer = "customer";
    /// <summary>An application managing its own customers, calling with X-Partner-Key.</summary>
    public const string Partner = "partner";
    /// <summary>The Access Point operator calling with X-Admin-Key.</summary>
    public const string Admin = "admin";
    /// <summary>The AS4 gateway delivering inbound documents with X-Gateway-Token.</summary>
    public const string Gateway = "gateway";
}

public static class CompassClaims
{
    public const string CustomerId = "compass:customer";
    public const string PartnerId = "compass:partner";
}

/// <summary>
/// One authentication scheme for the three kinds of callers. Keys are compared in constant time;
/// customer API keys are stored as SHA-256 hashes only.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    ICompassStore store,
    IOptions<CompassOptions> compass) : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    public const string SchemeName = "CompassApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var security = compass.Value.Security;

        if (Request.Headers.TryGetValue("X-Admin-Key", out var adminKey))
        {
            return FixedEquals(adminKey.ToString(), security.AdminApiKey)
                ? Success(Roles.Admin, [])
                : AuthenticateResult.Fail("Invalid admin key.");
        }

        if (Request.Headers.TryGetValue("X-Partner-Key", out var partnerKey))
        {
            var partner = string.IsNullOrEmpty(partnerKey.ToString()) ? null
                : await store.FindPartnerByApiKeyHashAsync(HashApiKey(partnerKey.ToString()));
            if (partner is null) return AuthenticateResult.Fail("Invalid partner key.");
            if (!partner.Active) return AuthenticateResult.Fail("Partner is disabled.");
            return Success(Roles.Partner, [new Claim(CompassClaims.PartnerId, partner.Id), new Claim(ClaimTypes.Name, partner.Name)]);
        }

        if (Request.Headers.TryGetValue("X-Gateway-Token", out var gatewayToken))
        {
            return FixedEquals(gatewayToken.ToString(), security.GatewayToken)
                ? Success(Roles.Gateway, [])
                : AuthenticateResult.Fail("Invalid gateway token.");
        }

        var apiKey = Request.Headers.TryGetValue("X-Api-Key", out var k) ? k.ToString()
            : Request.Headers.Authorization.ToString() is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth["Bearer ".Length..].Trim() : null;
        if (string.IsNullOrEmpty(apiKey)) return AuthenticateResult.NoResult();

        var customer = await store.FindCustomerByApiKeyHashAsync(HashApiKey(apiKey));
        if (customer is null) return AuthenticateResult.Fail("Invalid API key.");
        if (!customer.Active) return AuthenticateResult.Fail("Customer is deactivated.");
        return Success(Roles.Customer, [new Claim(CompassClaims.CustomerId, customer.Id), new Claim(ClaimTypes.Name, customer.Name)]);
    }

    private AuthenticateResult Success(string role, IEnumerable<Claim> claims)
    {
        var identity = new ClaimsIdentity(claims.Append(new Claim(ClaimTypes.Role, role)), SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    private static bool FixedEquals(string provided, string? expected) =>
        !string.IsNullOrEmpty(expected) &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(provided)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

    public static string HashApiKey(string apiKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey))).ToLowerInvariant();

    /// <summary>Creates a new random partner key ("cpk_test_…" / "cpk_live_…") and returns (key, hash, display prefix).</summary>
    public static (string Key, string Hash, string Prefix) NewPartnerKey(DbnaEnvironment env)
    {
        var key = Ids.Secret(env == DbnaEnvironment.Production ? "cpk_live" : "cpk_test");
        return (key, HashApiKey(key), key[..14] + "…");
    }

    /// <summary>Creates a new random API key and returns (key, hash, display prefix).</summary>
    public static (string Key, string Hash, string Prefix) NewApiKey(DbnaEnvironment env)
    {
        var key = Ids.Secret(env == DbnaEnvironment.Production ? "cmp_live" : "cmp_test");
        return (key, HashApiKey(key), key[..14] + "…");
    }
}

public static class ClaimsPrincipalExtensions
{
    public static string CustomerId(this ClaimsPrincipal user) =>
        user.FindFirstValue(CompassClaims.CustomerId) ?? throw new InvalidOperationException("Not a customer principal.");

    public static string PartnerId(this ClaimsPrincipal user) =>
        user.FindFirstValue(CompassClaims.PartnerId) ?? throw new InvalidOperationException("Not a partner principal.");
}
