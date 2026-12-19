using NodaTime;
using TradingEngine.Application.Listings;
using TradingEngine.Application.MarketData;
using TradingEngine.Application.Ports;
using TradingEngine.Domain.Instruments;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.Tests.Listings;

internal sealed class StubNativeQuoteUnitMap : INativeQuoteUnitMap
{
    public Result<NativeQuoteUnitResolution> Result { get; set; } =
        NativeQuoteUnitResolution.FromSources(null, "USD");

    public List<(string Exchange, string Symbol)> Calls { get; } = [];

    public Func<string, CancellationToken, Task<Result<NativeQuoteUnitResolution>>>? Responder { get; set; }

    public Task<Result<NativeQuoteUnitResolution>> ResolveAsync(
        string exchange,
        string symbol,
        CancellationToken cancellationToken)
    {
        Calls.Add((exchange, symbol));
        return Responder is null ? Task.FromResult(Result) : Responder(symbol, cancellationToken);
    }

    public static StubNativeQuoteUnitMap Configured(string currency)
    {
        return new StubNativeQuoteUnitMap
        {
            Result = NativeQuoteUnitResolution.FromSources(null, currency)
        };
    }

    public static StubNativeQuoteUnitMap Unconfigured()
    {
        return new StubNativeQuoteUnitMap
        {
            Result = NativeQuoteUnitResolution.FromSources(null, null)
        };
    }

    public static StubNativeQuoteUnitMap WithDefaultResolution()
    {
        return new StubNativeQuoteUnitMap
        {
            Result = Result<NativeQuoteUnitResolution>.Success(default)
        };
    }

    public static NativeQuoteUnitResolution SourceConflict()
    {
        return NativeQuoteUnitResolution.FromSources(CreatePersisted("USD"), "GBP");
    }

    public static ListingConfigurationSnapshot CreatePersisted(string unit)
    {
        Instant now = Instant.FromUtc(2026, 1, 2, 9, 30);
        InstrumentListing listing = InstrumentListing.Restore(
            "XTEST",
            "DEMO-2",
            "eToro",
            4242,
            "DEMO-2",
            "Test Exchange",
            "Demo Two",
            unit,
            ListingUnitSource.Administrator,
            "test-admin",
            now,
            now).Value;

        return new ListingConfigurationSnapshot(listing, [9, 9, 9, 9]);
    }
}
