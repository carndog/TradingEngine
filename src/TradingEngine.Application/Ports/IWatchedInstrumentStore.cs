using NodaTime;
using TradingEngine.Application.WatchedInstruments;
using TradingEngine.Domain.Instruments;
using TradingEngine.Domain.Results;

namespace TradingEngine.Application.Ports;

public interface IWatchedInstrumentStore
{
    Task<Guid?> FindActiveIdAsync(
        string exchange,
        string symbol,
        CancellationToken cancellationToken);

    Task<Result<WatchedInstrumentRegistrationReceipt>> AddAsync(
        WatchedInstrumentRegistration registration,
        CancellationToken cancellationToken);

    Task<Result<WatchedInstrumentConfiguration>> GetAsync(
        Guid instrumentId,
        Instant at,
        CancellationToken cancellationToken);

    Task<Result<WatchedInstrumentPage>> SearchAsync(
        string? query,
        int page,
        int pageSize,
        CancellationToken cancellationToken);

    Task<Result<WatchedInstrumentSettingsSnapshot>> GetSettingsAsync(
        Guid instrumentId,
        CancellationToken cancellationToken);

    Task<Result<WatchedInstrumentSettingsSnapshot>> SaveSettingsAsync(
        WatchedInstrument instrument,
        PriceDisplayPreferences display,
        byte[] expectedConcurrencyToken,
        CancellationToken cancellationToken);

    Task<Result<WatchedInstrumentBulkDeleteOutcome>> DeleteInstrumentsAsync(
        IReadOnlyList<WatchedInstrumentDeleteItem> items,
        Instant deletedAt,
        CancellationToken cancellationToken);
}
