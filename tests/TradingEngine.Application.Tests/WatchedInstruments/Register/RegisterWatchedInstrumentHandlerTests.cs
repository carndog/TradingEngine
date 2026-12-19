using NodaTime;
using NodaTime.Testing;
using TradingEngine.Application.MarketData;
using TradingEngine.Application.PriceCollection;
using TradingEngine.Application.Tests.Listings;
using TradingEngine.Application.Tests.PriceCollection;
using TradingEngine.Application.WatchedInstruments.Register;
using TradingEngine.Application.WatchedInstruments.Status;
using TradingEngine.Domain.Instruments;
using TradingEngine.Domain.MonitoringRules;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.Tests.WatchedInstruments.Register;

[TestFixture]
public sealed class RegisterWatchedInstrumentHandlerTests
{
    private static readonly Instant Now = Instant.FromUtc(2026, 1, 2, 9, 30);

    [TestCase(MonitoringState.Configured, "usd")]
    [TestCase(MonitoringState.Configured, "gbp")]
    [TestCase(MonitoringState.Monitored, "usd")]
    [TestCase(MonitoringState.Monitored, "gbp")]
    public async Task HandleAsync_ExistingListing_RejectsBeforeProviderOrWrites(MonitoringState state, string currency)
    {
        Guid existingId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        CapturingWatchedInstrumentStore store = new() { ExistingInstrumentId = existingId };
        StubMarketDataProvider provider = new()
        {
            ListingResponder = (_, _) => throw new InvalidOperationException("Provider is unavailable")
        };
        StubNativeQuoteUnitMap units = new();
        FakeClock clock = new(Now);
        RegisterWatchedInstrumentHandler handler = new(clock, store, provider, units,
            new MonitoringReadinessEvaluator(units, new StubMarketSessionPolicy(), clock));
        RegisterWatchedInstrument command = new(" demo-2 ", " xtest ", currency, 60, state,
            CreateDefinition(), "synthetic-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(command, CancellationToken.None);

        Assert.That(result.Error.Code, Is.EqualTo(WatchedInstrumentErrors.DuplicateBusinessKey.Code));
        Assert.That(result.Error.Extensions!["existingInstrumentId"], Is.EqualTo(existingId));
        Assert.That(store.RequestedIdentity, Is.EqualTo(("XTEST", "DEMO-2")));
        Assert.That(store.AddedRegistration, Is.Null);
        Assert.That(units.Calls, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HandleAsync_ConcurrentRegistrationWins_ReturnsDuplicateWithExistingReference(bool listingConflict)
    {
        Guid existingId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Error conflict = listingConflict ? InstrumentListingErrors.ConcurrentChange : WatchedInstrumentErrors.DuplicateBusinessKey;
        int lookups = 0;
        CapturingWatchedInstrumentStore store = new(conflict)
        {
            ActiveIdResponder = () => ++lookups == 1 ? null : existingId
        };
        RegisterWatchedInstrumentHandler handler = CreateHandler(new FakeClock(Now), store);
        RegisterWatchedInstrument command = new("DEMO-2", "XTEST", "GBP", 60,
            MonitoringState.Configured, CreateDefinition(), "synthetic-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(command, CancellationToken.None);

        Assert.That(result.Error.Code, Is.EqualTo(WatchedInstrumentErrors.DuplicateBusinessKey.Code));
        Assert.That(result.Error.Extensions!["existingInstrumentId"], Is.EqualTo(existingId));
        Assert.That(lookups, Is.EqualTo(2));
    }

    [Test]
    public async Task HandleAsync_WithValidCommand_UsesClockAndStoresRegistration()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        ChartAnalysisDefinition definition = CreateDefinition();
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            definition,
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value.Instrument.Id,
                Is.EqualTo(CapturingWatchedInstrumentStore.DefaultGeneratedId));
            Assert.That(store.AddedRegistration, Is.Not.Null);
            Assert.That(store.AddedRegistration!.Fields.Symbol, Is.EqualTo("DEMO-2"));
            Assert.That(store.AddedRegistration.Fields.Exchange, Is.EqualTo("XTEST"));
            Assert.That(store.AddedRegistration.Fields.QuoteCurrency, Is.EqualTo("GBP"));
            Assert.That(store.AddedRegistration.Fields.SamplingIntervalSeconds, Is.EqualTo(60));
            Assert.That(store.AddedRegistration.MonitoringState, Is.EqualTo(MonitoringState.Configured));
            Assert.That(store.AddedRegistration.CreatedAt, Is.EqualTo(Now));
            Assert.That(store.AddedRegistration.Definition, Is.SameAs(definition));
            Assert.That(result.Value.Instrument.Symbol, Is.EqualTo("DEMO-2"));
            Assert.That(result.Value.Instrument.Exchange, Is.EqualTo("XTEST"));
            Assert.That(result.Value.Instrument.QuoteCurrency, Is.EqualTo("GBP"));
            Assert.That(result.Value.Instrument.SamplingIntervalSeconds, Is.EqualTo(60));
            Assert.That(result.Value.Instrument.CreatedAt, Is.EqualTo(Now));
            Assert.That(result.Value.Instrument.LastChangedAt, Is.EqualTo(Now));
            Assert.That(
                result.Value.Instrument.MonitoringState,
                Is.EqualTo(MonitoringState.Configured));
            Assert.That(
                result.Value.Listing.ResolutionState,
                Is.EqualTo(ListingResolutionState.Resolved));
            Assert.That(result.Value.Listing.UnitState, Is.EqualTo(ListingUnitState.Unconfirmed));
            Assert.That(store.AddedRegistration.Listing, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WithConfirmedNativeUnit_PersistsListingConfiguration()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin",
            "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(store.AddedRegistration?.Listing, Is.Not.Null);
            Assert.That(store.AddedRegistration!.Listing!.Exchange, Is.EqualTo("XTEST"));
            Assert.That(store.AddedRegistration.Listing.Symbol, Is.EqualTo("DEMO-2"));
            Assert.That(store.AddedRegistration.Listing.Provider, Is.EqualTo("eToro"));
            Assert.That(store.AddedRegistration.Listing.ProviderInstrumentId, Is.EqualTo(4242));
            Assert.That(store.AddedRegistration.Listing.NativeQuoteCurrency, Is.EqualTo("GBP"));
            Assert.That(store.AddedRegistration.Listing.Source, Is.EqualTo(ListingUnitSource.Administrator));
            Assert.That(store.AddedRegistration.Listing.ConfirmedBy, Is.EqualTo("test-admin"));
            Assert.That(store.AddedRegistration.Listing.ConfirmedAt, Is.EqualTo(Now));
            Assert.That(result.Value.Listing.UnitState, Is.EqualTo(ListingUnitState.Confirmed));
            Assert.That(result.Value.Listing.NativeQuoteCurrency, Is.EqualTo("GBP"));
            Assert.That(
                result.Value.Listing.UnitSource,
                Is.EqualTo(ListingUnitSource.Administrator));
        });
    }

    [Test]
    public async Task HandleAsync_WhenListingUnknownAndConfigured_RegistersWithNotFoundResolution()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        StubMarketDataProvider provider = new()
        {
            ListingResponder = (_, _) =>
                Task.FromResult<Result<MarketListing>>(MarketDataErrors.InstrumentMappingUnresolved)
        };
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store, provider);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value.Listing.ResolutionState,
                Is.EqualTo(ListingResolutionState.NotFound));
            Assert.That(
                result.Value.Listing.ResolutionDetailCode,
                Is.EqualTo(MarketDataErrors.InstrumentMappingUnresolved.Code));
            Assert.That(store.AddedRegistration, Is.Not.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenListingUnknownAndMonitored_ReturnsResolutionError()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        StubMarketDataProvider provider = new()
        {
            ListingResponder = (_, _) =>
                Task.FromResult<Result<MarketListing>>(MarketDataErrors.InstrumentMappingUnresolved)
        };
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            clock,
            store,
            provider,
            quoteUnits: StubNativeQuoteUnitMap.Configured("GBP"));
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Monitored,
            CreateDefinition(),
            "test-admin",
            "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error, Is.EqualTo(MarketDataErrors.InstrumentMappingUnresolved));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenProviderUnavailableAndConfigured_RegistersWithUnavailableResolution()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        StubMarketDataProvider provider = new()
        {
            ListingResponder = (_, _) =>
                Task.FromResult<Result<MarketListing>>(MarketDataErrors.ProviderUnavailable)
        };
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store, provider);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value.Listing.ResolutionState,
                Is.EqualTo(ListingResolutionState.Unavailable));
            Assert.That(
                result.Value.Listing.ResolutionDetailCode,
                Is.EqualTo(MarketDataErrors.ProviderUnavailable.Code));
            Assert.That(store.AddedRegistration, Is.Not.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenProviderUnavailableAndMonitored_ReturnsProviderError()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        StubMarketDataProvider provider = new()
        {
            ListingResponder = (_, _) =>
                Task.FromResult<Result<MarketListing>>(MarketDataErrors.ProviderUnavailable)
        };
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store, provider);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Monitored,
            CreateDefinition(),
            "test-admin",
            "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(
                result.Error.Code,
                Is.EqualTo(MarketDataErrors.ProviderUnavailable.Code));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenReadinessFails_StagesNoListingOrInstrument()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            clock,
            store,
            quoteUnits: StubNativeQuoteUnitMap.Configured("GBP"),
            sessionPolicy: new StubMarketSessionPolicy
            {
                Responder = (_, _) => ExchangeSessionStatus.Unconfigured
            });
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xother",
            "gbp",
            60,
            MonitoringState.Monitored,
            CreateDefinition(),
            "test-admin",
            "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(
                result.Error.Code,
                Is.EqualTo(PriceCollectionErrors.ExchangeSessionUnconfigured.Code));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenMonitoredAndUnitUnconfirmed_ReturnsUnconfiguredError()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            clock,
            store,
            quoteUnits: StubNativeQuoteUnitMap.Unconfigured());
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Monitored,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error.Code, Is.EqualTo(MarketDataErrors.QuoteCurrencyUnconfigured.Code));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_DefaultUnitResolution_RejectsRegistrationBeforeSaving()
    {
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            new FakeClock(Now),
            store,
            quoteUnits: StubNativeQuoteUnitMap.WithDefaultResolution());
        RegisterWatchedInstrument command = new(
            "demo-2", "xtest", "gbp", 60, MonitoringState.Configured, CreateDefinition(), "test-admin", "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(command, CancellationToken.None);

        Assert.That(result.Error.Code, Is.EqualTo(MarketDataErrors.ProviderUnavailable.Code));
        Assert.That(store.AddedRegistration, Is.Null);
    }

    [Test]
    public async Task HandleAsync_WhenConfirmedUnitConflictsWithDeployment_ReturnsSourceConflict()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        StubNativeQuoteUnitMap quoteUnits = StubNativeQuoteUnitMap.Configured("USD");
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            clock,
            store,
            quoteUnits: quoteUnits);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin",
            "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error.Code, Is.EqualTo(MarketDataErrors.QuoteCurrencySourceConflict.Code));
            Assert.That(result.Error.Extensions!["persistedCurrency"], Is.Null);
            Assert.That(result.Error.Extensions["deploymentCurrency"], Is.EqualTo("USD"));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenConfirmedUnitConflictsWithInstrument_ReturnsQuoteConflict()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            clock,
            store,
            quoteUnits: StubNativeQuoteUnitMap.Unconfigured());
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "usd",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin",
            "gbp");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error.Code, Is.EqualTo(MarketDataErrors.QuoteCurrencyConflict.Code));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WithInvalidCommand_ReturnsErrorAndSkipsStore()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        RegisterWatchedInstrument command = new(
            "",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error, Is.EqualTo(WatchedInstrumentErrors.SymbolRequired));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WithUndefinedMonitoringState_ReturnsErrorAndSkipsStore()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            (MonitoringState)99,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error, Is.EqualTo(WatchedInstrumentErrors.MonitoringStateUndefined));
            Assert.That(store.AddedRegistration, Is.Null);
        });
    }

    [Test]
    public async Task HandleAsync_WhenStoreRejectsConfiguration_ReturnsStoreError()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new(
            WatchedInstrumentErrors.DuplicateBusinessKey);
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsFailure, Is.True);
            Assert.That(result.Error, Is.EqualTo(WatchedInstrumentErrors.DuplicateBusinessKey));
        });
    }

    [Test]
    public async Task HandleAsync_WhenCancelled_PropagatesCancellation()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin");
        CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => handler.HandleAsync(command, cancellation.Token));
    }

    [Test]
    public async Task HandleAsync_WithUnrepresentableClockInstant_ThrowsBeforeStoreCall()
    {
        Instant now = Now.PlusNanoseconds(50);
        FakeClock clock = new(now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(clock, store);
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Configured,
            CreateDefinition(),
            "test-admin");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => handler.HandleAsync(command, CancellationToken.None));

        Assert.That(store.AddedRegistration, Is.Null);
    }

    [Test]
    public async Task HandleAsync_WithMonitoredState_StartsMonitoring()
    {
        FakeClock clock = new(Now);
        CapturingWatchedInstrumentStore store = new();
        RegisterWatchedInstrumentHandler handler = CreateHandler(
            clock,
            store,
            quoteUnits: StubNativeQuoteUnitMap.Configured("GBP"));
        RegisterWatchedInstrument command = new(
            "demo-2",
            "xtest",
            "gbp",
            60,
            MonitoringState.Monitored,
            CreateDefinition(),
            "test-admin");

        Result<WatchedInstrumentRegistrationOutcome> result = await handler.HandleAsync(
            command,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(
                result.Value.Instrument.MonitoringState,
                Is.EqualTo(MonitoringState.Monitored));
            Assert.That(result.Value.Instrument.LastChangedAt, Is.EqualTo(Now));
            Assert.That(
                store.AddedRegistration!.MonitoringState,
                Is.EqualTo(MonitoringState.Monitored));
        });
    }

    private static RegisterWatchedInstrumentHandler CreateHandler(
        FakeClock clock,
        CapturingWatchedInstrumentStore store,
        StubMarketDataProvider? provider = null,
        StubNativeQuoteUnitMap? quoteUnits = null,
        StubMarketSessionPolicy? sessionPolicy = null)
    {
        StubNativeQuoteUnitMap units = quoteUnits ?? StubNativeQuoteUnitMap.Unconfigured();
        return new RegisterWatchedInstrumentHandler(
            clock,
            store,
            provider ?? new StubMarketDataProvider(),
            units,
            new MonitoringReadinessEvaluator(
                units,
                sessionPolicy ?? new StubMarketSessionPolicy(),
                clock));
    }

    private static ChartAnalysisDefinition CreateDefinition()
    {
        return ChartAnalysisDefinition.Create(
            4,
            [
                ChartZone.Create(
                    ChartAnalysisIdentifier.From("support-a").Value,
                    95m,
                    100m,
                    105m,
                    [
                        ChartCondition.Create(
                            ChartConditionType.BuyZone,
                            ChartAnalysisIdentifier.From("publish-signal").Value).Value,
                        ChartCondition.Create(
                            ChartConditionType.SupportLoss,
                            ChartAnalysisIdentifier.From("publish-signal").Value).Value
                    ]).Value
            ],
            []).Value;
    }
}
