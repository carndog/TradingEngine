using TradingEngine.Application.Listings;

namespace TradingEngine.Application.MarketData;

public sealed record ConfiguredQuoteUnit
{
    internal ConfiguredQuoteUnit(ListingConfigurationSnapshot? persisted, string? deploymentCurrency)
    {
        NativeQuoteCurrency = persisted?.Listing.NativeQuoteCurrency
            ?? deploymentCurrency
            ?? throw new ArgumentNullException(nameof(deploymentCurrency));
        Persisted = persisted;
        DeploymentCurrency = deploymentCurrency;
    }

    public string NativeQuoteCurrency { get; }

    public ListingConfigurationSnapshot? Persisted { get; }

    public string? DeploymentCurrency { get; }
}
