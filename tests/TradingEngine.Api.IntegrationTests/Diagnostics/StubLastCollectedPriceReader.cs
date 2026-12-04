using NodaTime;
using TradingEngine.Api.Diagnostics;

namespace TradingEngine.Api.IntegrationTests.Diagnostics;

internal sealed class StubLastCollectedPriceReader : ILastCollectedPriceReader
{
    public Instant? LastCollected { get; set; }

    public Exception? Failure { get; set; }

    public int Calls { get; private set; }

    public Task<Instant?> ReadAsync(CancellationToken cancellationToken)
    {
        Calls++;
        if (Failure is not null)
        {
            return Task.FromException<Instant?>(Failure);
        }

        return Task.FromResult(LastCollected);
    }
}
