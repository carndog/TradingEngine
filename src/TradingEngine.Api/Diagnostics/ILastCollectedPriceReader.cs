using NodaTime;

namespace TradingEngine.Api.Diagnostics;

internal interface ILastCollectedPriceReader
{
    Task<Instant?> ReadAsync(CancellationToken cancellationToken);
}
