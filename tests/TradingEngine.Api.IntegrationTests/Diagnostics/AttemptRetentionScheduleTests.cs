using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using NodaTime.Testing;
using TradingEngine.Api.PriceCollection;
using TradingEngine.Infrastructure.Persistence;

namespace TradingEngine.Api.IntegrationTests.Diagnostics;

[TestFixture]
public sealed class AttemptRetentionScheduleTests
{
    [Test]
    public async Task RunOnceAsync_FailureThenRecovery_ReturnsToDailySchedule()
    {
        FakeClock clock = new(Instant.FromUtc(2024, 1, 1, 0, 0));
        AttemptRetentionHostedService worker = CreateWorker(clock);

        TimeSpan retry = await worker.RunOnceAsync(
            (_, _, _) => throw new TimeoutException(), CancellationToken.None);
        clock.Advance(Duration.FromTimeSpan(retry));
        Instant? recorded = null;
        int limit = 0;
        TimeSpan daily = await worker.RunOnceAsync((now, batches, _) =>
        {
            recorded = now;
            limit = batches;
            return Task.FromResult((2L, 2L, 0L));
        }, CancellationToken.None);

        Assert.That(retry, Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(daily, Is.EqualTo(TimeSpan.FromDays(1)));
        Assert.That(recorded, Is.EqualTo(clock.GetCurrentInstant()));
        Assert.That(limit, Is.EqualTo(1000));
    }

    [Test]
    public async Task RunOnceAsync_Shutdown_PropagatesCancellation()
    {
        AttemptRetentionHostedService worker = CreateWorker(new FakeClock(Instant.FromUtc(2024, 1, 1, 0, 0)));
        CancellationToken cancelled = new(true);

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await worker.RunOnceAsync((_, _, token) => throw new OperationCanceledException(token), cancelled));
    }

    private static AttemptRetentionHostedService CreateWorker(IClock clock)
    {
        return new AttemptRetentionHostedService(new CollectionAttemptRetention(string.Empty),
            clock, TimeProvider.System, NullLogger<AttemptRetentionHostedService>.Instance);
    }
}
