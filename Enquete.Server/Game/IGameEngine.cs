using System.Security.Claims;
using Enquete.Shared.Dtos;

namespace Enquete.Server.Game;

/// <summary>
/// Résultat d'une création ou d'une adhésion à une session incluant les groupes SignalR à joindre.
/// </summary>
public sealed record SessionJoinResult(
    SessionLobbyStateDto LobbyState,
    IReadOnlyList<string> SessionGroups);

/// <summary>
/// Résultat de reconnexion d'un joueur à une session existante, incluant les groupes SignalR et le snapshot filtré si actif.
/// </summary>
public sealed record SessionReconnectResult(
    string SessionId,
    IReadOnlyList<string> SessionGroups,
    GameSnapshotDto? Snapshot);

/// <summary>
/// Moteur de jeu autoritatif côté serveur orchestrant les sessions, actions asymétriques et projections cloisonnées.
/// </summary>
public interface IGameEngine
{
    IReadOnlyList<ScenarioSummaryDto> ListScenarios();

    IReadOnlyList<SessionSummaryDto> ListSessions();

    Task<SessionJoinResult> CreateSessionAsync(
        ClaimsPrincipal caller,
        string connectionId,
        CreateSessionRequest request,
        CancellationToken cancellationToken = default);

    Task<SessionJoinResult> JoinSessionAsync(
        ClaimsPrincipal caller,
        string connectionId,
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> LeaveSessionAsync(
        ClaimsPrincipal caller,
        string connectionId,
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SessionReconnectResult>> HandleReconnectAsync(
        ClaimsPrincipal caller,
        string connectionId,
        CancellationToken cancellationToken = default);

    Task HandleDisconnectAsync(
        string connectionId,
        CancellationToken cancellationToken = default);

    Task StartSessionAsync(
        ClaimsPrincipal caller,
        string sessionId,
        CancellationToken cancellationToken = default);

    Task TickActiveSessionsAsync(CancellationToken cancellationToken = default);

    GameSnapshotDto BuildSnapshot(
        ClaimsPrincipal caller,
        string sessionId);

    DebriefingDto BuildDebriefing(
        ClaimsPrincipal caller,
        string sessionId);

    Task<ActionResultDto> InspecterAsync(
        ClaimsPrincipal caller,
        InspectRequest request,
        CancellationToken cancellationToken = default);

    Task<ActionResultDto> TransmettreIndiceAsync(
        ClaimsPrincipal caller,
        TransmitClueRequest request,
        CancellationToken cancellationToken = default);

    Task<ActionResultDto> AccuserAsync(
        ClaimsPrincipal caller,
        AccuseRequest request,
        CancellationToken cancellationToken = default);

    Task<ActionResultDto> SaboterAsync(
        ClaimsPrincipal caller,
        SabotageRequest request,
        CancellationToken cancellationToken = default);
}
