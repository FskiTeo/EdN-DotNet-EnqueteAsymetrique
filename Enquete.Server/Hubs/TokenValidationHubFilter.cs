using Enquete.Server.Auth;
using Microsoft.AspNetCore.SignalR;

namespace Enquete.Server.Hubs;

/// <summary>
/// Filtre SignalR vérifiant l'expiration et la révocation du jeton à la connexion et à chaque invocation Hub.
/// </summary>
public sealed class TokenValidationHubFilter(
    TimeProvider timeProvider,
    ITokenRevocationStore revocationStore,
    IActiveConnectionTokenMonitor connectionMonitor,
    ILogger<TokenValidationHubFilter> logger) : IHubFilter
{
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly ITokenRevocationStore _revocationStore = revocationStore ?? throw new ArgumentNullException(nameof(revocationStore));
    private readonly IActiveConnectionTokenMonitor _connectionMonitor = connectionMonitor ?? throw new ArgumentNullException(nameof(connectionMonitor));
    private readonly ILogger<TokenValidationHubFilter> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task OnConnectedAsync(
        HubLifetimeContext context,
        Func<HubLifetimeContext, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var status = TokenSessionValidator.Validate(
            context.Context.User,
            _timeProvider,
            _revocationStore);

        if (status is TokenSessionStatus.Expired or TokenSessionStatus.Revoked)
        {
            var userId = context.Context.User?.GetUserId() ?? "inconnu";
            _logger.LogWarning(
                "Connexion SignalR refusée par le filtre de jeton : ConnectionId={ConnectionId}, UserId={UserId}, Reason={Reason}.",
                context.Context.ConnectionId,
                userId,
                status);
            context.Context.Abort();
            return;
        }

        if (status == TokenSessionStatus.Valid)
        {
            _connectionMonitor.Register(
                context.Context.ConnectionId,
                context.Context.User!,
                context.Context.Abort);

            try
            {
                await next(context);
            }
            catch
            {
                _connectionMonitor.Unregister(context.Context.ConnectionId);
                throw;
            }

            return;
        }

        await next(context);
    }

    public async Task OnDisconnectedAsync(
        HubLifetimeContext context,
        Exception? exception,
        Func<HubLifetimeContext, Exception?, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        try
        {
            await next(context, exception);
        }
        finally
        {
            _connectionMonitor.Unregister(context.Context.ConnectionId);
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);
        ArgumentNullException.ThrowIfNull(next);

        var status = TokenSessionValidator.Validate(
            invocationContext.Context.User,
            _timeProvider,
            _revocationStore);

        if (status != TokenSessionStatus.Valid)
        {
            var userId = invocationContext.Context.User?.GetUserId() ?? "inconnu";
            _logger.LogWarning(
                "Invocation Hub refusée suite à l'invalidation du jeton : ConnectionId={ConnectionId}, UserId={UserId}, HubMethod={HubMethod}, Reason={Reason}.",
                invocationContext.Context.ConnectionId,
                userId,
                invocationContext.HubMethodName,
                status);

            _connectionMonitor.Unregister(invocationContext.Context.ConnectionId);
            invocationContext.Context.Abort();

            throw new HubException(status switch
            {
                TokenSessionStatus.Expired => "Votre jeton d'authentification a expiré. Veuillez vous reconnecter.",
                TokenSessionStatus.Revoked => "Votre session d'authentification a été révoquée. Veuillez vous reconnecter.",
                _ => "Identité utilisateur invalide."
            });
        }

        return await next(invocationContext);
    }
}
