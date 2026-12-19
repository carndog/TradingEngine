using TradingEngine.Application.Listings;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.MarketData;

public sealed record QuoteUnitSourceConflict
{
    internal QuoteUnitSourceConflict(ListingConfigurationSnapshot persisted, string deploymentCurrency)
    {
        Persisted = persisted;
        DeploymentCurrency = deploymentCurrency;
    }

    public ListingConfigurationSnapshot Persisted { get; }

    public string DeploymentCurrency { get; }

    internal static Error CreateError(ListingConfigurationSnapshot? persisted, string deploymentCurrency)
    {
        return MarketDataErrors.QuoteCurrencySourceConflict
            .WithExtension("persistedCurrency", persisted?.Listing.NativeQuoteCurrency)
            .WithExtension("deploymentCurrency", deploymentCurrency);
    }
}
