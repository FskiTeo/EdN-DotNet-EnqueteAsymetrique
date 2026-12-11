namespace Enquete.Server.Auth;

/// <summary>
/// Registre des jetons JWT et sessions utilisateur révoqués côté serveur.
/// </summary>
public interface ITokenRevocationStore
{
    void RevokeToken(string jti, DateTimeOffset? expiresAtUtc = null);

    void RevokeUser(string userId, DateTimeOffset? revokedBeforeUtc = null);

    bool IsTokenRevoked(string? jti, string? userId, DateTimeOffset? issuedAtUtc = null);

    int PurgeExpiredEntries();
}
