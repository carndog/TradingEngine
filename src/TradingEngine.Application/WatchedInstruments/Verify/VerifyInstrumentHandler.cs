using NodaTime;
using TradingEngine.Application.MarketData;
using TradingEngine.Application.Ports;
using TradingEngine.Application.PriceCollection;
using TradingEngine.Application.WatchedInstruments.Status;
using TradingEngine.Domain.Instruments;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.WatchedInstruments.Verify;

public sealed class VerifyInstrumentHandler
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);
    private readonly IMarketDataProvider _provider;
    private readonly INativeQuoteUnitMap _units;
    private readonly MonitoringReadinessEvaluator _readiness;
    private readonly IMarketSessionPolicy _sessions;
    private readonly IClock _clock;
    private readonly TimeProvider _timeProvider;
    private readonly IWatchedInstrumentStore _store;

    public VerifyInstrumentHandler(IMarketDataProvider provider, INativeQuoteUnitMap units,
        MonitoringReadinessEvaluator readiness, IMarketSessionPolicy sessions, IClock clock,
        TimeProvider timeProvider, IWatchedInstrumentStore store)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _units = units ?? throw new ArgumentNullException(nameof(units));
        _readiness = readiness ?? throw new ArgumentNullException(nameof(readiness));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<Result<InstrumentVerification>> HandleAsync(
        VerifyInstrument command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        Result<string> symbol = WatchedInstrument.NormalizeSymbol(command.Symbol);
        if (symbol.IsFailure)
        {
            return symbol.Error;
        }

        Result<string> exchange = WatchedInstrument.NormalizeExchange(command.Exchange);
        if (exchange.IsFailure)
        {
            return exchange.Error;
        }

        Result<string> currency = string.IsNullOrWhiteSpace(command.QuoteCurrency)
            ? string.Empty : WatchedInstrument.NormalizeQuoteCurrency(command.QuoteCurrency);
        if (currency.IsFailure)
        {
            return currency.Error;
        }

        Result<string>? requestedUnit = command.NativeQuoteCurrency is null
            ? null : InstrumentListing.NormalizeNativeUnit(command.NativeQuoteCurrency);
        if (requestedUnit is { IsFailure: true })
        {
            return requestedUnit.Error;
        }

        MarketInstrumentIdentity identity = new(exchange.Value, symbol.Value, currency.Value);
        Guid? existingId = await _store.FindActiveIdAsync(identity.Exchange, identity.Symbol, cancellationToken);
        MarketSessionDecision session = MarketSessionDecision.FromStatus(ExchangeSessionStatus.CalendarUnavailable);
        using CancellationTokenSource budget = new(RequestBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, budget.Token);
        InstrumentVerification result = new(identity, ListingResolutionState.Unavailable, null, null,
            null, MarketDataErrors.ProviderUnavailable.Code, session, null, null);
        if (existingId is not null)
        {
            return result with { ExistingInstrumentId = existingId };
        }

        InstrumentVerificationStage stage = InstrumentVerificationStage.Session;

        try
        {
            session = _sessions.GetDecision(identity.Exchange, _clock.GetCurrentInstant());
            result = result with { Session = session };
            stage = InstrumentVerificationStage.Listing;
            Result<MarketListing> resolved = await _provider.ResolveListingAsync(
                new MarketListingQuery(identity.Exchange, identity.Symbol), linked.Token);
            if (resolved.IsFailure)
            {
                return result with
                {
                    ResolutionState = ListingStatusEvaluator.MapResolutionError(resolved.Error),
                    ResolutionDetailCode = resolved.Error.Code,
                    ReadinessDetailCode = resolved.Error.Code
                };
            }

            result = result with { ResolutionState = ListingResolutionState.Resolved, Listing = resolved.Value };
            stage = InstrumentVerificationStage.Readiness;
            Result<NativeQuoteUnitResolution> sources = await _units.ResolveAsync(
                identity.Exchange, identity.Symbol, linked.Token);
            if (sources.IsFailure)
            {
                return result with { ReadinessDetailCode = sources.Error.Code };
            }

            string? providerUnit = resolved.Value.NativeQuoteCurrency;
            Error? unitError = sources.Value switch
            {
                QuoteUnitSourceConflict => MarketDataErrors.QuoteCurrencySourceConflict,
                ConfiguredQuoteUnit configured when providerUnit is not null
                    && configured.NativeQuoteCurrency != providerUnit => MarketDataErrors.QuoteCurrencySourceConflict,
                ConfiguredQuoteUnit or UnconfiguredQuoteUnit => null,
                null => MarketDataErrors.ProviderUnavailable
            };
            if (unitError is not null)
            {
                return result with { ReadinessDetailCode = unitError.Code };
            }

            string? nativeUnit = sources.Value is ConfiguredQuoteUnit unit ? unit.NativeQuoteCurrency : providerUnit;
            result = result with { NativeQuoteCurrency = nativeUnit };
            if (identity.QuoteCurrency.Length == 0 && nativeUnit is not null)
            {
                identity = identity with { QuoteCurrency = nativeUnit };
                result = result with { Identity = identity };
            }

            if (nativeUnit is not null && requestedUnit is { IsSuccess: true } && requestedUnit.Value != nativeUnit)
            {
                return result with { ReadinessDetailCode = MarketDataErrors.QuoteCurrencyConflict.Code };
            }

            Result ready = await _readiness.EvaluateAsync(identity.Exchange, identity.Symbol,
                identity.QuoteCurrency, linked.Token, nativeUnit);
            result = result with { ReadinessDetailCode = ready.IsFailure ? ready.Error.Code : null };
            if (ready.IsFailure)
            {
                if (ready.Error.Code == MarketDataErrors.QuoteCurrencySourceConflict.Code)
                {
                    return result with
                    {
                        NativeQuoteCurrency = null,
                        Identity = identity with { QuoteCurrency = currency.Value }
                    };
                }

                return result;
            }

            stage = InstrumentVerificationStage.Session;
            session = _sessions.GetDecision(identity.Exchange, _clock.GetCurrentInstant());
            result = result with { Session = session };
            if (session.Status != ExchangeSessionStatus.Open)
            {
                return result with { QuoteDetailCode = session.BlockingError?.Code };
            }

            stage = InstrumentVerificationStage.Quote;
            Result<MarketQuote> quote = await _provider.GetCurrentQuoteAsync(identity, linked.Token);
            stage = InstrumentVerificationStage.Session;
            session = _sessions.GetDecision(identity.Exchange, _clock.GetCurrentInstant());
            result = result with { Session = session };
            if (session.Status != ExchangeSessionStatus.Open)
            {
                return result with { QuoteDetailCode = session.BlockingError?.Code };
            }

            if (quote.IsFailure)
            {
                return result with { QuoteDetailCode = quote.Error.Code };
            }

            if (quote.Value.Instrument != identity || quote.Value.Provider != resolved.Value.Provider
                || quote.Value.ProviderInstrumentId != resolved.Value.ProviderInstrumentId)
            {
                return result with { QuoteDetailCode = MarketDataErrors.ProviderUnavailable.Code };
            }

            if (quote.Value.Bid is null && quote.Value.Ask is null)
            {
                return result with { QuoteDetailCode = MarketDataErrors.PriceUnavailable.Code };
            }

            return result with { Quote = quote.Value };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            string code = exception is OperationCanceledException or TimeoutException
                ? MarketDataErrors.ProviderTimeout.Code : MarketDataErrors.ProviderUnavailable.Code;
            if (stage == InstrumentVerificationStage.Session)
            {
                MarketSessionDecision unavailable = MarketSessionDecision.FromStatus(ExchangeSessionStatus.CalendarUnavailable);
                return result with
                {
                    Session = unavailable,
                    ResolutionDetailCode = result.Listing is null ? unavailable.ReasonCode : result.ResolutionDetailCode,
                    ReadinessDetailCode = unavailable.ReasonCode
                };
            }

            if (stage == InstrumentVerificationStage.Listing)
            {
                return result with { ResolutionDetailCode = code, ReadinessDetailCode = code };
            }

            if (stage == InstrumentVerificationStage.Readiness)
            {
                return result with { ReadinessDetailCode = code };
            }

            return result with { QuoteDetailCode = code };
        }
    }
}
