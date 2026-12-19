using TradingEngine.Application.Listings;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.MarketData;

public union NativeQuoteUnitResolution(ConfiguredQuoteUnit, UnconfiguredQuoteUnit, QuoteUnitSourceConflict)
{
    private static readonly UnconfiguredQuoteUnit Unconfigured = new();

    public static NativeQuoteUnitResolution FromSources(
        ListingConfigurationSnapshot? persisted,
        string? deploymentCurrency)
    {
        if (persisted is null && deploymentCurrency is null)
        {
            return Unconfigured;
        }

        if (deploymentCurrency is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(deploymentCurrency);
        }

        if (persisted is not null
            && deploymentCurrency is not null
            && string.Equals(
                persisted.Listing.NativeQuoteCurrency,
                deploymentCurrency,
                StringComparison.OrdinalIgnoreCase) is false)
        {
            return new QuoteUnitSourceConflict(persisted, deploymentCurrency);
        }

        return new ConfiguredQuoteUnit(persisted, deploymentCurrency);
    }

    internal Error? CheckSources(string? proposedCurrency = null)
    {
        return this switch
        {
            QuoteUnitSourceConflict conflict => QuoteUnitSourceConflict.CreateError(
                conflict.Persisted, conflict.DeploymentCurrency),
            ConfiguredQuoteUnit { DeploymentCurrency: string currency } configured
                when proposedCurrency is not null && currency != proposedCurrency =>
                    QuoteUnitSourceConflict.CreateError(configured.Persisted, currency),
            ConfiguredQuoteUnit or UnconfiguredQuoteUnit => null,
            null => MarketDataErrors.ProviderUnavailable
        };
    }

    internal Error? CollectionError(string requestedCurrency)
    {
        return this switch
        {
            QuoteUnitSourceConflict => MarketDataErrors.QuoteCurrencySourceConflict,
            UnconfiguredQuoteUnit => MarketDataErrors.QuoteCurrencyUnconfigured,
            ConfiguredQuoteUnit configured when configured.NativeQuoteCurrency != requestedCurrency =>
                MarketDataErrors.QuoteCurrencyConflict,
            ConfiguredQuoteUnit => null,
            null => MarketDataErrors.ProviderUnavailable
        };
    }

    public Error? CheckCurrency(
        string exchange,
        string symbol,
        string requestedCurrency,
        StringComparison comparison,
        string? pendingCurrency = null)
    {
        Error? error = this switch
        {
            QuoteUnitSourceConflict conflict => QuoteUnitSourceConflict.CreateError(
                conflict.Persisted, conflict.DeploymentCurrency),
            ConfiguredQuoteUnit configured => CompareCurrency(
                configured.NativeQuoteCurrency, pendingCurrency, requestedCurrency, comparison),
            UnconfiguredQuoteUnit => CompareCurrency(null, pendingCurrency, requestedCurrency, comparison),
            null => MarketDataErrors.ProviderUnavailable
        };

        return error?.WithExtension("exchange", exchange).WithExtension("symbol", symbol);
    }

    private static Error? CompareCurrency(
        string? configuredCurrency,
        string? pendingCurrency,
        string requestedCurrency,
        StringComparison comparison)
    {
        string? currency = pendingCurrency ?? configuredCurrency;
        if (currency is null)
        {
            return MarketDataErrors.QuoteCurrencyUnconfigured
                .WithExtension("requestedCurrency", requestedCurrency);
        }

        if (string.Equals(currency, requestedCurrency, comparison) is false)
        {
            return MarketDataErrors.QuoteCurrencyConflict
                .WithExtension("providerCurrency", configuredCurrency)
                .WithExtension("requestedCurrency", requestedCurrency);
        }

        return null;
    }
}
