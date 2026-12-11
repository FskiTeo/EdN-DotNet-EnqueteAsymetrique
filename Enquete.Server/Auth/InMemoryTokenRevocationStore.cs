using System.Collections.Concurrent;

namespace Enquete.Server.Auth;

/// <summary>
/// Implémentation thread-safe en mémoire de <see cref="ITokenRevocationStore"/>.
/// </summary>
public sealed class InMemoryTokenRevocationStore(TimeProvider? timeProvider = null) : ITokenRevocationStore
{
    public static readonly TimeSpan DefaultTokenRetention = TimeSpan.FromHours(24);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _revokedUsers = new(StringComparer.Ordinal);

    public void RevokeToken(string jti, DateTimeOffset? expiresAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jti);

        var retentionUntil = expiresAtUtc ?? _timeProvider.GetUtcNow().Add(DefaultTokenRetention);
        _revokedTokens.AddOrUpdate(
            jti,
            retentionUntil,
            (_, existing) => retentionUntil > existing ? retentionUntil : existing);
    }

    public void RevokeUser(string userId, DateTimeOffset? revokedBeforeUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var cutoff = revokedBeforeUtc ?? _timeProvider.GetUtcNow();
        _revokedUsers.AddOrUpdate(
            userId,
            cutoff,
            (_, existing) => cutoff > existing ? cutoff : existing);
    }

    public bool IsTokenRevoked(string? jti, string? userId, DateTimeOffset? issuedAtUtc = null)
    {
        if (!string.IsNullOrWhiteSpace(jti) && _revokedTokens.ContainsKey(jti))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(userId) &&
            _revokedUsers.TryGetValue(userId, out var revokedBefore) &&
            (issuedAtUtc is null || issuedAtUtc.Value <= revokedBefore))
        {
            return true;
        }

        return false;
    }

    public int PurgeExpiredEntries()
    {
        var now = _timeProvider.GetUtcNow();
        var purged = 0;

        foreach (var entry in _revokedTokens)
        {
            if (entry.Value <= now && _revokedTokens.TryRemove(entry))
            {
                purged++;
            }
        }

        return purged;
    }
}
