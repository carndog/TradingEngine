using NodaTime;
using TradingEngine.Infrastructure.Persistence;

namespace TradingEngine.Api.PriceCollection;

internal sealed class AttemptRetentionHostedService(
    CollectionAttemptRetention retention,
    IClock clock,
    TimeProvider time,
    ILogger<AttemptRetentionHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromDays(1), time);
        do
        {
            Instant now = clock.GetCurrentInstant();
            Instant cutoff = CollectionAttemptRetention.Cutoff(now);
            long start = time.GetTimestamp();
            try
            {
                (long eligible, long removed, long remaining) =
                    await retention.RunAsync(now, 1000, stoppingToken);
                logger.LogInformation(
                    "Attempt retention cutoff {Cutoff}, eligible {Eligible}, removed {Removed}, backlog {Remaining}, elapsed {Elapsed}.",
                    cutoff, eligible, removed, remaining, time.GetElapsedTime(start));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogError(
                    "Attempt retention failed at cutoff {Cutoff} after {Elapsed} ({ErrorType}). Committed batches will be excluded on retry.",
                    cutoff, time.GetElapsedTime(start), error.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
