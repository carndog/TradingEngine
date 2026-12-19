using NodaTime;
using TradingEngine.Application.MarketData;
using TradingEngine.Application.Ports;
using TradingEngine.Application.PriceCollection;
using TradingEngine.Application.Time;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.WatchedInstruments.Status;

public sealed class MonitoringReadinessEvaluator
{
    private readonly INativeQuoteUnitMap _quoteUnits;
    private readonly IMarketSessionPolicy _sessionPolicy;
    private readonly IClock _clock;

    public MonitoringReadinessEvaluator(
        INativeQuoteUnitMap quoteUnits,
        IMarketSessionPolicy sessionPolicy,
        IClock clock)
    {
        _quoteUnits = quoteUnits ?? throw new ArgumentNullException(nameof(quoteUnits));
        _sessionPolicy = sessionPolicy
            ?? throw new ArgumentNullException(nameof(sessionPolicy));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<Result> EvaluateAsync(
        string exchange,
        string symbol,
        string quoteCurrency,
        CancellationToken cancellationToken,
        string? pendingNativeQuoteCurrency = null)
    {
        Result<NativeQuoteUnitResolution> resolved = await _quoteUnits.ResolveAsync(
            exchange,
            symbol,
            cancellationToken);
        if (resolved.IsFailure)
        {
            return resolved.Error;
        }

        Error? error = resolved.Value.CheckCurrency(
            exchange, symbol, quoteCurrency, StringComparison.Ordinal, pendingNativeQuoteCurrency);
        if (error is not null)
        {
            return error;
        }

        MarketSessionDecision decision = _sessionPolicy.GetDecision(exchange, _clock.GetCurrentInstant());
        if (decision.Status is ExchangeSessionStatus.Unconfigured or ExchangeSessionStatus.CalendarUnavailable)
        {
            return decision.BlockingError!;
        }

        return Result.Success();
    }
}
