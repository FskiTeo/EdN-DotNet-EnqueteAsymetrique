using System.Globalization;
using System.Security.Claims;

namespace Enquete.Server.Auth;

/// <summary>
/// État de validité temporelle et de révocation d'un jeton de session SignalR.
/// </summary>
public enum TokenSessionStatus
{
    Valid,
    MissingIdentity,
    Expired,
    Revoked
}

/// <summary>
/// Helpers purs de lecture des claims temporels JWT et de validation d'expiration/révocation.
/// </summary>
public static class TokenSessionValidator
{
    public const string ExpirationClaimType = "exp";
    public const string IssuedAtClaimType = "iat";
    public const string NotBeforeClaimType = "nbf";
    public const string TokenIdClaimType = "jti";

    private const long MinUnixSeconds = -62135596800;
    private const long MaxUnixSeconds = 253402300799;

    public static bool TryGetExpirationUtc(ClaimsPrincipal principal, out DateTimeOffset expiresAtUtc)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return TryParseUnixTimestampClaim(principal, ExpirationClaimType, out expiresAtUtc);
    }

    public static bool TryGetIssuedAtUtc(ClaimsPrincipal principal, out DateTimeOffset issuedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (TryParseUnixTimestampClaim(principal, IssuedAtClaimType, out issuedAtUtc))
        {
            return true;
        }

        return TryParseUnixTimestampClaim(principal, NotBeforeClaimType, out issuedAtUtc);
    }

    public static string? GetTokenId(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var jti = principal.FindFirstValue(TokenIdClaimType);
        return string.IsNullOrWhiteSpace(jti) ? null : jti;
    }

    public static TokenSessionStatus Validate(
        ClaimsPrincipal? principal,
        TimeProvider timeProvider,
        ITokenRevocationStore revocationStore)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(revocationStore);

        if (principal?.Identity?.IsAuthenticated != true)
        {
            return TokenSessionStatus.MissingIdentity;
        }

        var userId = principal.GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return TokenSessionStatus.MissingIdentity;
        }

        if (!TryGetExpirationUtc(principal, out var expiresAtUtc) ||
            expiresAtUtc <= timeProvider.GetUtcNow())
        {
            return TokenSessionStatus.Expired;
        }

        DateTimeOffset? issuedAtUtc = TryGetIssuedAtUtc(principal, out var iat) ? iat : null;
        if (revocationStore.IsTokenRevoked(GetTokenId(principal), userId, issuedAtUtc))
        {
            return TokenSessionStatus.Revoked;
        }

        return TokenSessionStatus.Valid;
    }

    private static bool TryParseUnixTimestampClaim(
        ClaimsPrincipal principal,
        string claimType,
        out DateTimeOffset timestampUtc)
    {
        var rawValue = principal.FindFirstValue(claimType);
        if (string.IsNullOrWhiteSpace(rawValue) ||
            !long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds) ||
            unixSeconds < MinUnixSeconds ||
            unixSeconds > MaxUnixSeconds)
        {
            timestampUtc = default;
            return false;
        }

        timestampUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        return true;
    }
}
