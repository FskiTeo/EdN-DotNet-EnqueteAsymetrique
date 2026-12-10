using Enquete.Server.Auth;
using Enquete.Shared.Contracts;
using Enquete.Shared.Dtos;
using Enquete.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Enquete.Server.Hubs;

/// <summary>
/// Hub SignalR principal du jeu d'enquête asymétrique avec cloisonnement par groupes serveur.
/// </summary>
[Authorize]
public sealed class EnqueteHub(TimeProvider timeProvider, ILogger<EnqueteHub> logger)
    : Hub<IEnqueteClient>, IEnqueteHub
{
    private const string NotAvailableInMilestoneMessage = "Fonctionnalité non disponible dans ce jalon.";

    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly ILogger<EnqueteHub> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public override async Task OnConnectedAsync()
    {
        var user = Context.User;
        var userId = user?.GetUserId();

        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning(
                "Connexion SignalR refusée (identité absente ou non authentifiée) : ConnectionId={ConnectionId}.",
                Context.ConnectionId);
            Context.Abort();
            return;
        }

        var groups = HubGroupResolver.ResolveConnectionGroups(user);
        foreach (var group in groups)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        }

        _logger.LogInformation(
            "Connexion SignalR établie : ConnectionId={ConnectionId}, UserId={UserId}, GroupCount={GroupCount}, Groups={Groups}.",
            Context.ConnectionId,
            userId,
            groups.Count,
            string.Join(", ", groups));

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = Context.User?.GetUserId() ?? "inconnu";

        if (exception is null)
        {
            _logger.LogInformation(
                "Déconnexion SignalR : ConnectionId={ConnectionId}, UserId={UserId}.",
                Context.ConnectionId,
                userId);
        }
        else
        {
            _logger.LogWarning(
                exception,
                "Déconnexion SignalR avec erreur : ConnectionId={ConnectionId}, UserId={UserId}.",
                Context.ConnectionId,
                userId);
        }

        await base.OnDisconnectedAsync(exception);
    }

    public Task<PingResponse> PingAsync()
    {
        var user = Context.User;
        var userId = user?.GetUserId();

        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
        {
            throw new HubException("Identité utilisateur invalide.");
        }

        var userName = user.GetUserName() ?? userId;
        var roles = user.GetGameRoles()
            .Select(r => r.ToKeycloakRole())
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();
        var habilitation = user.GetHabilitationLevel();
        var groups = HubGroupResolver.ResolveConnectionGroups(user);

        return Task.FromResult(new PingResponse(
            userId,
            userName,
            roles,
            (int)habilitation,
            groups,
            _timeProvider.GetUtcNow()));
    }

    public Task<SessionLobbyStateDto> CreateSessionAsync(CreateSessionRequest request) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<SessionLobbyStateDto> JoinSessionAsync(string sessionId) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task LeaveSessionAsync(string sessionId) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<IReadOnlyList<ScenarioSummaryDto>> ListScenariosAsync() =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<IReadOnlyList<SessionSummaryDto>> ListSessionsAsync() =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task StartSessionAsync(string sessionId) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<GameSnapshotDto> RequestSnapshotAsync(string sessionId) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<DebriefingDto?> RequestDebriefingAsync(string sessionId) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<ActionResultDto> InspecterAsync(InspectRequest request) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<ActionResultDto> TransmettreIndiceAsync(TransmitClueRequest request) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<ActionResultDto> AccuserAsync(AccuseRequest request) =>
        throw new HubException(NotAvailableInMilestoneMessage);

    public Task<ActionResultDto> SaboterAsync(SabotageRequest request) =>
        throw new HubException(NotAvailableInMilestoneMessage);
}
