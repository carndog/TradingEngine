using TradingEngine.Application.Listings;
using TradingEngine.Application.MarketData;
using TradingEngine.Application.Ports;
using TradingEngine.Domain.Instruments;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.WatchedInstruments.Status;

public sealed class ListingStatusEvaluator
{
    private readonly INativeQuoteUnitMap _quoteUnits;

    public ListingStatusEvaluator(INativeQuoteUnitMap quoteUnits)
    {
        _quoteUnits = quoteUnits ?? throw new ArgumentNullException(nameof(quoteUnits));
    }

    public async Task<Result<ListingStatusInfo>> EvaluateAsync(
        string exchange,
        string symbol,
        CancellationToken cancellationToken)
    {
        Result<NativeQuoteUnitResolution> resolved = await _quoteUnits.ResolveAsync(
            exchange,
            symbol,
            cancellationToken);
        if (resolved.IsFailure)
        {
            return resolved.Error;
        }

        if (resolved.Value is null)
        {
            return MarketDataErrors.ProviderUnavailable;
        }

        return Compose(resolved.Value, null, null);
    }

    public static ListingStatusInfo Compose(
        NativeQuoteUnitResolution resolution,
        ListingResolutionState? resolutionState,
        string? resolutionDetailCode)
    {
        (ListingUnitState unitState, ListingConfigurationSnapshot? persisted, string? deploymentCurrency) =
            resolution switch
            {
                ConfiguredQuoteUnit { Persisted: not null } unit =>
                    (ListingUnitState.Confirmed, unit.Persisted, unit.DeploymentCurrency),
                ConfiguredQuoteUnit unit => (ListingUnitState.Deployment, null, unit.DeploymentCurrency),
                UnconfiguredQuoteUnit => (ListingUnitState.Unconfirmed, null, null),
                QuoteUnitSourceConflict conflict =>
                    (ListingUnitState.Conflict, conflict.Persisted, conflict.DeploymentCurrency),
                null => throw new ArgumentException("The quote unit resolution is empty.", nameof(resolution))
            };

        InstrumentListing? listing = persisted?.Listing;
        bool deploymentConfigured = deploymentCurrency is not null;
        string? nativeUnit = listing?.NativeQuoteCurrency ?? deploymentCurrency;
        ListingUnitSource? source = listing?.Source
            ?? (deploymentConfigured ? ListingUnitSource.Deployment : null);

        return new ListingStatusInfo(
            unitState,
            nativeUnit,
            source,
            deploymentConfigured,
            listing,
            persisted?.ConcurrencyToken,
            resolutionState,
            resolutionDetailCode);
    }

    public static ListingResolutionState MapResolutionError(Error error)
    {
        if (error.Code == MarketDataErrors.InstrumentMappingUnresolved.Code)
        {
            return ListingResolutionState.NotFound;
        }

        if (error.Code == MarketDataErrors.InstrumentMappingAmbiguous.Code)
        {
            return ListingResolutionState.Ambiguous;
        }

        if (error.Code == MarketDataErrors.ExchangeMappingUnconfigured.Code)
        {
            return ListingResolutionState.UnsupportedVenue;
        }

        return ListingResolutionState.Unavailable;
    }
}
