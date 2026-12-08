using Enquete.Shared.Enums;

namespace Enquete.Shared.Dtos;

/// <summary>
/// Résumé d'un scénario disponible au catalogue.
/// </summary>
public sealed record ScenarioSummaryDto(
    string ScenarioId,
    string Title,
    string Description,
    int MinPlayers,
    int MaxPlayers,
    int DurationMinutes);

/// <summary>
/// Résumé public d'une session listée dans le lobby.
/// </summary>
public sealed record SessionSummaryDto(
    string SessionId,
    string ScenarioId,
    GamePhase Phase,
    int PlayerCount,
    int MaxPlayers,
    DateTimeOffset CreatedAtUtc,
    string? ScenarioTitle = null);

/// <summary>
/// Requête de création d'une nouvelle session de jeu.
/// </summary>
public sealed record CreateSessionRequest(string ScenarioId);

/// <summary>
/// État public du lobby d'une session (aucune fuite de rôle ou d'habilitation).
/// </summary>
public sealed record SessionLobbyStateDto(
    string SessionId,
    string ScenarioId,
    GamePhase Phase,
    IReadOnlyList<PlayerPublicDto> Players,
    bool CanStart,
    string? HostUserId = null,
    string? ScenarioTitle = null);
