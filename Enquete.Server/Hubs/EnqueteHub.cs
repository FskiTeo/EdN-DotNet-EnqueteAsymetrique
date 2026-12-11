using System.Security.Claims;
using Enquete.Server.Auth;
using Enquete.Server.Game;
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
public sealed class EnqueteHub(
    IGameEngine gameEngine,
    TimeProvider timeProvider,
    ILogger<EnqueteHub> logger)
    : Hub<IEnqueteClient>, IEnqueteHub
{
    private readonly IGameEngine _gameEngine = gameEngine ?? throw new ArgumentNullException(nameof(gameEngine));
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
        await AddToGroupsAsync(groups);

        var reconnectedSessions = await _gameEngine.HandleReconnectAsync(
            user,
            Context.ConnectionId,
            Context.ConnectionAborted);

        foreach (var reconnected in reconnectedSessions)
        {
            await AddToGroupsAsync(reconnected.SessionGroups);

            if (reconnected.Snapshot is not null)
            {
                await Clients.Caller.ReceiveSnapshot(reconnected.Snapshot);
            }
        }

        _logger.LogInformation(
            "Connexion SignalR établie : ConnectionId={ConnectionId}, UserId={UserId}, GroupCount={GroupCount}, Groups={Groups}, ReconnectedSessionCount={ReconnectedSessionCount}.",
            Context.ConnectionId,
            userId,
            groups.Count,
            string.Join(", ", groups),
            reconnectedSessions.Count);

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = Context.User?.GetUserId() ?? "inconnu";

        await _gameEngine.HandleDisconnectAsync(Context.ConnectionId);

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
        var user = RequireAuthenticatedUser();
        var userId = user.GetUserId()!;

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

    public async Task<SessionLobbyStateDto> CreateSessionAsync(CreateSessionRequest request)
    {
        var user = RequireAuthenticatedUser();
        var result = await _gameEngine.CreateSessionAsync(
            user,
            Context.ConnectionId,
            request,
            Context.ConnectionAborted);

        await AddToGroupsAsync(result.SessionGroups);
        return result.LobbyState;
    }

    public async Task<SessionLobbyStateDto> JoinSessionAsync(string sessionId)
    {
        var user = RequireAuthenticatedUser();
        var result = await _gameEngine.JoinSessionAsync(
            user,
            Context.ConnectionId,
            sessionId,
            Context.ConnectionAborted);

        await AddToGroupsAsync(result.SessionGroups);
        return result.LobbyState;
    }

    public async Task LeaveSessionAsync(string sessionId)
    {
        var user = RequireAuthenticatedUser();
        var sessionGroups = await _gameEngine.LeaveSessionAsync(
            user,
            Context.ConnectionId,
            sessionId,
            Context.ConnectionAborted);

        await RemoveFromGroupsAsync(sessionGroups);
    }

    public Task<IReadOnlyList<ScenarioSummaryDto>> ListScenariosAsync()
    {
        RequireAuthenticatedUser();
        return Task.FromResult(_gameEngine.ListScenarios());
    }

    public Task<IReadOnlyList<SessionSummaryDto>> ListSessionsAsync()
    {
        RequireAuthenticatedUser();
        return Task.FromResult(_gameEngine.ListSessions());
    }

    public Task StartSessionAsync(string sessionId)
    {
        var user = RequireAuthenticatedUser();
        return _gameEngine.StartSessionAsync(user, sessionId, Context.ConnectionAborted);
    }

    public Task<GameSnapshotDto> RequestSnapshotAsync(string sessionId)
    {
        var user = RequireAuthenticatedUser();
        return Task.FromResult(_gameEngine.BuildSnapshot(user, sessionId));
    }

    public Task<DebriefingDto?> RequestDebriefingAsync(string sessionId)
    {
        var user = RequireAuthenticatedUser();
        return Task.FromResult<DebriefingDto?>(_gameEngine.BuildDebriefing(user, sessionId));
    }

    public Task<ActionResultDto> InspecterAsync(InspectRequest request)
    {
        var user = RequireAuthenticatedUser();
        return _gameEngine.InspecterAsync(user, request, Context.ConnectionAborted);
    }

    public Task<ActionResultDto> TransmettreIndiceAsync(TransmitClueRequest request)
    {
        var user = RequireAuthenticatedUser();
        return _gameEngine.TransmettreIndiceAsync(user, request, Context.ConnectionAborted);
    }

    public Task<ActionResultDto> AccuserAsync(AccuseRequest request)
    {
        var user = RequireAuthenticatedUser();
        return _gameEngine.AccuserAsync(user, request, Context.ConnectionAborted);
    }

    public Task<ActionResultDto> SaboterAsync(SabotageRequest request)
    {
        var user = RequireAuthenticatedUser();
        return _gameEngine.SaboterAsync(user, request, Context.ConnectionAborted);
    }

    private ClaimsPrincipal RequireAuthenticatedUser()
    {
        var user = Context.User;
        var userId = user?.GetUserId();

        if (user?.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId))
        {
            throw new HubException("Identité utilisateur invalide.");
        }

        return user;
    }

    private async Task AddToGroupsAsync(IReadOnlyList<string> groups)
    {
        foreach (var group in groups)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        }
    }

    private async Task RemoveFromGroupsAsync(IReadOnlyList<string> groups)
    {
        foreach (var group in groups)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
        }
    }
}
