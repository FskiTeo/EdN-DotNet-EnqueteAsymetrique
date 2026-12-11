using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Enquete.Server.Auth;
using Enquete.Shared.Constants;
using Microsoft.IdentityModel.Tokens;

namespace Enquete.Tests.Integration;

/// <summary>
/// Fabrique de jetons JWT signés en mémoire avec une clé éphémère générée à l'exécution pour les tests d'intégration.
/// </summary>
public static class TestJwtTokenFactory
{
    public const string Issuer = "https://test-keycloak.local/realms/enquete";
    public const string Audience = "enquete-server";

    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Clé symétrique éphémère générée dynamiquement pour la session de tests (aucun secret statique).
    /// </summary>
    public static SymmetricSecurityKey SigningKey { get; } = new(RandomNumberGenerator.GetBytes(32));

    public static string CreateValidToken(
        string subject = "user-1",
        string? preferredUsername = "enqueteur.test",
        IEnumerable<string>? roles = null,
        string? habilitation = "0",
        TimeSpan? lifetime = null,
        DateTimeOffset? issuedAt = null) =>
        CreateToken(
            subject: subject,
            preferredUsername: preferredUsername,
            roles: roles,
            habilitation: habilitation,
            lifetime: lifetime,
            issuedAt: issuedAt);

    public static string CreateExpiredToken(
        string subject = "user-1",
        string? preferredUsername = "enqueteur.test",
        IEnumerable<string>? roles = null,
        string? habilitation = "0") =>
        CreateToken(
            subject: subject,
            preferredUsername: preferredUsername,
            roles: roles,
            habilitation: habilitation,
            lifetime: TimeSpan.FromMinutes(-5));

    public static string CreateWrongAudienceToken(
        string subject = "user-1",
        string? preferredUsername = "enqueteur.test",
        IEnumerable<string>? roles = null,
        string? habilitation = "0",
        string wrongAudience = "wrong-audience") =>
        CreateToken(
            subject: subject,
            preferredUsername: preferredUsername,
            roles: roles,
            habilitation: habilitation,
            audience: wrongAudience);

    public static string CreateInvalidSignatureToken(
        string subject = "user-1",
        string? preferredUsername = "enqueteur.test",
        IEnumerable<string>? roles = null,
        string? habilitation = "0")
    {
        var rogueSigningKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        return CreateToken(
            subject: subject,
            preferredUsername: preferredUsername,
            roles: roles,
            habilitation: habilitation,
            signingKey: rogueSigningKey);
    }

    public static string CreateToken(
        string subject = "user-1",
        string? preferredUsername = "enqueteur.test",
        IEnumerable<string>? roles = null,
        string? habilitation = "0",
        TimeSpan? lifetime = null,
        string? issuer = null,
        string? audience = null,
        SymmetricSecurityKey? signingKey = null,
        DateTimeOffset? issuedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(lifetime ?? DefaultLifetime);
        var notBefore = expiresAt <= now ? expiresAt.AddMinutes(-10) : now.AddMinutes(-1);
        var issuedAtUtc = issuedAt ?? now;
        var issuedAtUnix = issuedAtUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        var roleArray = roles?.ToArray() ?? [];
        var realmAccessJson = JsonSerializer.Serialize(new { roles = roleArray });

        var claims = new List<Claim>
        {
            new(KeycloakClaimsTransformation.SubjectClaimType, subject),
            new(EnqueteClaimTypes.RealmAccess, realmAccessJson),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.Iat, issuedAtUnix, ClaimValueTypes.Integer64)
        };

        if (preferredUsername is not null)
        {
            claims.Add(new Claim(KeycloakClaimsTransformation.PreferredUsernameClaimType, preferredUsername));
        }

        if (habilitation is not null)
        {
            claims.Add(new Claim(EnqueteClaimTypes.Habilitation, habilitation));
        }

        var credentials = new SigningCredentials(
            signingKey ?? SigningKey,
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: issuer ?? Issuer,
            audience: audience ?? Audience,
            claims: claims,
            notBefore: notBefore.UtcDateTime,
            expires: expiresAt.UtcDateTime,
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
