using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;

namespace CashBridge.Participants.Identity;

/// <summary>Every issued token, used client assertion and attempt to sign in leaves a row. Once an hour this worker deletes the ones that ended more than a day ago.</summary>
internal sealed partial class TokenCleaner(IServiceScopeFactory scopes, TimeProvider clock, ILogger<TokenCleaner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CleanAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailure(exception);
            }
        }
    }

    public async Task CleanAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ParticipantsDbContext>();
        var now = clock.GetUtcNow();
        var threshold = now.AddDays(-1);
        await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>().PruneAsync(threshold, cancellationToken);
        await context.UsedClientAssertions
            .Where(assertion => assertion.ExpiresAt < threshold)
            .ExecuteDeleteAsync(cancellationToken);
        await context.SignInAttempts
            .Where(attempts => attempts.FailuresEndAt < threshold && (attempts.KnownUntil == null || attempts.KnownUntil < now))
            .ExecuteDeleteAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().PruneAsync(threshold, cancellationToken);
    }

    [LoggerMessage(LogLevel.Error, "Deleting old tokens failed. The next attempt is in an hour")]
    private partial void LogFailure(Exception exception);
}
