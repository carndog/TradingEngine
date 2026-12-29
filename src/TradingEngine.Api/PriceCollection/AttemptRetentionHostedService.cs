using Microsoft.Data.SqlClient;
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
        TimeSpan delay = TimeSpan.FromMinutes(2);
        while (stoppingToken.IsCancellationRequested is false)
        {
            await Task.Delay(delay, time, stoppingToken);
            delay = await RunOnceAsync(retention.RunAsync, stoppingToken);
        }
    }

    internal async Task<TimeSpan> RunOnceAsync(
        Func<Instant, int, CancellationToken, Task<(long Eligible, long Removed, long Remaining)>> run,
        CancellationToken stoppingToken)
    {
        Instant now = clock.GetCurrentInstant();
        Instant cutoff = CollectionAttemptRetention.Cutoff(now);
        long start = time.GetTimestamp();
        try
        {
            (long eligible, long removed, long remaining) = await run(now, 1000, stoppingToken);
            logger.LogInformation(
                "Attempt retention cutoff {Cutoff}, eligible {Eligible}, removed {Removed}, backlog {Remaining}, elapsed {Elapsed}.",
                cutoff, eligible, removed, remaining, time.GetElapsedTime(start));
            return TimeSpan.FromDays(1);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            int? number = (error as SqlException)?.Number;
            string stage = error.Data["RetentionStage"] as string ?? "execute";
            logger.LogError(
                "Attempt retention failed at cutoff {Cutoff} after {Elapsed} ({ErrorType}, stage {Stage}, SQL {Number}). Retrying in five minutes.",
                cutoff, time.GetElapsedTime(start), error.GetType().Name, stage, number);
            return TimeSpan.FromMinutes(5);
        }
    }
}
