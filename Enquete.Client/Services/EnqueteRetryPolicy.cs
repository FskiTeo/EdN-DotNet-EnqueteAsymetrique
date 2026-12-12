using Microsoft.AspNetCore.SignalR.Client;

namespace Enquete.Client.Services;

/// <summary>
/// Politique de reconnexion automatique SignalR avec backoff progressif borné et arrêt immédiat en cas d'expiration de session.
/// </summary>
public sealed class EnqueteRetryPolicy : IRetryPolicy
{
    public const int MaxRetryAttempts = 10;

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30)
    ];

    private readonly Func<RetryContext, bool>? _shouldStopRetrying;
    private readonly Action<int, TimeSpan?>? _onRetryScheduled;
    private readonly int _maxRetryAttempts;

    public EnqueteRetryPolicy(
        Func<RetryContext, bool>? shouldStopRetrying = null,
        Action<int, TimeSpan?>? onRetryScheduled = null,
        int maxRetryAttempts = MaxRetryAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetryAttempts, 1);

        _shouldStopRetrying = shouldStopRetrying;
        _onRetryScheduled = onRetryScheduled;
        _maxRetryAttempts = maxRetryAttempts;
    }

    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        ArgumentNullException.ThrowIfNull(retryContext);

        if (_shouldStopRetrying?.Invoke(retryContext) == true)
        {
            return null;
        }

        if (retryContext.PreviousRetryCount >= _maxRetryAttempts)
        {
            return null;
        }

        var previousCount = Math.Max(0, (int)retryContext.PreviousRetryCount);
        var delay = RetryDelays[Math.Min(previousCount, RetryDelays.Length - 1)];

        _onRetryScheduled?.Invoke(previousCount + 1, delay);
        return delay;
    }
}
