using System.Security.Cryptography;
using System.Text;

namespace GameApi.Security;

/// <summary>
/// Fixed-time comparison against a configured API key -- vendored from
/// altered-bga-api's AlteredBgaApi.Security.ApiKeyAuth as-is. Used by the
/// admin adjustment endpoint (ApiKeys:Adjustment) and DeckApi's
/// GET /api/tournament-decks feed (ApiKeys:DeckApi): unlike the read
/// endpoints (AlteredAuth bearer + "bga-game-history" scope), each is gated
/// on its own dedicated per-consumer secret.
/// </summary>
public static class ApiKeyAuth
{
    public static bool Matches(string? presentedKey, string? configuredKey)
    {
        // Nothing presented can ever match an unconfigured key -- misconfiguration
        // fails closed rather than accepting everything.
        if (string.IsNullOrEmpty(configuredKey) || string.IsNullOrEmpty(presentedKey))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(presentedKey), Encoding.UTF8.GetBytes(configuredKey));
    }

    public static string? PresentedBearerKey(HttpContext httpContext)
    {
        const string bearerPrefix = "Bearer ";
        var header = httpContext.Request.Headers.Authorization.ToString();
        return header.StartsWith(bearerPrefix, StringComparison.Ordinal) ? header[bearerPrefix.Length..] : null;
    }
}

/// <summary>Endpoint metadata identifying the static API key required before parameter/body binding runs.</summary>
public sealed record RequiredApiKeyMetadata(string? ExpectedKey);

public static class ApiKeyEndpointExtensions
{
    public static RouteHandlerBuilder RequireApiKey(this RouteHandlerBuilder builder, string? expectedKey) =>
        builder.WithMetadata(new RequiredApiKeyMetadata(expectedKey));
}
