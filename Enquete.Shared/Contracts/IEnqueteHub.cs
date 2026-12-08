using Enquete.Shared.Dtos;

namespace Enquete.Shared.Contracts;

/// <summary>
/// Contrat SignalR Client -> Serveur. Aucun paramètre de rôle ou d'habilitation n'est accepté du client.
/// </summary>
public interface IEnqueteHub
{
    Task<PingResponse> PingAsync();

    Task<SessionLobbyStateDto> CreateSessionAsync(CreateSessionRequest request);

    Task<SessionLobbyStateDto> JoinSessionAsync(string sessionId);

    Task LeaveSessionAsync(string sessionId);

    Task<IReadOnlyList<ScenarioSummaryDto>> ListScenariosAsync();

    Task<IReadOnlyList<SessionSummaryDto>> ListSessionsAsync();

    Task StartSessionAsync(string sessionId);

    Task<GameSnapshotDto> RequestSnapshotAsync(string sessionId);

    Task<DebriefingDto?> RequestDebriefingAsync(string sessionId);

    Task<ActionResultDto> InspecterAsync(InspectRequest request);

    Task<ActionResultDto> TransmettreIndiceAsync(TransmitClueRequest request);

    Task<ActionResultDto> AccuserAsync(AccuseRequest request);

    Task<ActionResultDto> SaboterAsync(SabotageRequest request);
}
