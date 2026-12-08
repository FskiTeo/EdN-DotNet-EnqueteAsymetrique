namespace Enquete.Shared.Dtos;

/// <summary>
/// Réponse de diagnostic d'authentification et d'appartenance aux groupes SignalR.
/// </summary>
public sealed record PingResponse(
    string UserId,
    string UserName,
    IReadOnlyList<string> Roles,
    int HabilitationLevel,
    IReadOnlyList<string> Groups,
    DateTimeOffset ServerTimestampUtc);
