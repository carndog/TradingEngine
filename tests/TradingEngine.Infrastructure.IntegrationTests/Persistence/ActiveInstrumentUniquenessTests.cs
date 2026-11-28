using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;
using Testcontainers.MsSql;
using TradingEngine.Application.WatchedInstruments;
using TradingEngine.Domain.Instruments;
using TradingEngine.Domain.MonitoringRules;
using TradingEngine.Domain.Results;
using TradingEngine.Infrastructure.MonitoringRules.Xml;
using TradingEngine.Infrastructure.Persistence;

namespace TradingEngine.Infrastructure.IntegrationTests.Persistence;

[TestFixture]
public sealed class ActiveInstrumentUniquenessTests
{
    private const string PreviousMigration = "20261127190432_ResistanceEntryAlerts";
    private static readonly Instant Now = Instant.FromUtc(2026, 1, 2, 12, 0);
    private MsSqlContainer _container = null!;
    private string _database = null!;
    private readonly ChartAnalysisDefinitionXmlSerializer _serializer = new();

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04").Build();
        await _container.StartAsync();
    }

    [SetUp]
    public void SetUp() => _database = $"ListingUniqueness{Guid.NewGuid():N}";

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await _container.DisposeAsync();

    [TestCase(MonitoringState.Configured, "USD")]
    [TestCase(MonitoringState.Configured, "GBP")]
    [TestCase(MonitoringState.Monitored, "USD")]
    [TestCase(MonitoringState.Monitored, "GBP")]
    public async Task AddAsync_DifferentCurrencyOrState_RejectsDuplicateAndPreservesHistory(
        MonitoringState state, string currency)
    {
        await MigrateAsync();
        Result<WatchedInstrumentRegistrationReceipt> first = await AddAsync(Registration("DEMO-2", "XTEST", "USD"));
        WatchedInstrumentRegistration duplicate = Registration(" demo-2 ", " xtest ", currency) with { MonitoringState = state };

        Result<WatchedInstrumentRegistrationReceipt> second = await AddAsync(duplicate);

        Assert.That(first.IsSuccess, Is.True);
        Assert.That(second.Error.Code, Is.EqualTo(WatchedInstrumentErrors.DuplicateBusinessKey.Code));
        await AssertCountsAsync(1, 1, 1);
        await AssertHistoryAsync(first.Value.InstrumentId);
        await using TradingEngineDbContext context = CreateContext();
        SqlServerWatchedInstrumentStore store = new(context, _serializer);
        Assert.That(await store.FindActiveIdAsync("XTEST", "DEMO-2", CancellationToken.None), Is.EqualTo(first.Value.InstrumentId));
    }

    [Test]
    public async Task AddAsync_DifferentExchanges_PreservesDistinctListings()
    {
        await MigrateAsync();

        Result<WatchedInstrumentRegistrationReceipt> first = await AddAsync(Registration("DEMO-2", "XTEST", "USD"));
        Result<WatchedInstrumentRegistrationReceipt> second = await AddAsync(Registration("DEMO-2", "XOTHER", "USD"));

        Assert.That(first.IsSuccess && second.IsSuccess, Is.True);
        Assert.That(first.Value.InstrumentId, Is.Not.EqualTo(second.Value.InstrumentId));
        await AssertCountsAsync(2, 2, 2);
    }

    [Test]
    public async Task AddAsync_ConcurrentCurrencies_PersistsOneCompleteRegistration()
    {
        await MigrateAsync();

        Result<WatchedInstrumentRegistrationReceipt>[] results = await Task.WhenAll(
            AddAsync(Registration("DEMO-2", "XTEST", "USD")),
            AddAsync(Registration("DEMO-2", "XTEST", "GBP")));

        Assert.That(results.Count(result => result.IsSuccess), Is.EqualTo(1));
        Assert.That(results.Single(result => result.IsFailure).Error.Code,
            Is.EqualTo(WatchedInstrumentErrors.DuplicateBusinessKey.Code));
        await AssertCountsAsync(1, 1, 1);
        await AssertHistoryAsync(results.Single(result => result.IsSuccess).Value.InstrumentId);
    }

    [Test]
    public async Task AddAsync_DeletedListing_AllowsReregistrationAndKeepsHistory()
    {
        await MigrateAsync();
        Result<WatchedInstrumentRegistrationReceipt> first = await AddAsync(Registration("DEMO-2", "XTEST", "USD"));
        await DeleteAsync(first.Value.InstrumentId);
        await using (TradingEngineDbContext context = CreateContext())
        {
            SqlServerWatchedInstrumentStore store = new(context, _serializer);
            Assert.That(await store.FindActiveIdAsync("XTEST", "DEMO-2", CancellationToken.None), Is.Null);
        }

        Result<WatchedInstrumentRegistrationReceipt> replacement = await AddAsync(Registration("DEMO-2", "XTEST", "GBP"));

        Assert.That(replacement.IsSuccess, Is.True);
        Assert.That(replacement.Value.InstrumentId, Is.Not.EqualTo(first.Value.InstrumentId));
        await AssertCountsAsync(2, 2, 2);
        await AssertHistoryAsync(first.Value.InstrumentId);
        await AssertHistoryAsync(replacement.Value.InstrumentId);
    }

    [Test]
    public async Task MigrateAsync_ConflictingActiveListings_StopsWithoutChangingRowsOrIndex()
    {
        await MigrateAsync(PreviousMigration);
        Result<WatchedInstrumentRegistrationReceipt> first = await AddAsync(Registration("DEMO-2", "XTEST", "USD"));
        Result<WatchedInstrumentRegistrationReceipt> second = await AddAsync(Registration("DEMO-2", "XTEST", "GBP"));

        SqlException? error = await Assert.ThrowsAsync<SqlException>(() => MigrateAsync());

        Assert.That(error!.Number, Is.EqualTo(51000));
        Assert.That(error.Message, Does.Contain("approved remediation plan"));
        await AssertCountsAsync(2, 2, 2);
        await AssertHistoryAsync(first.Value.InstrumentId);
        await AssertHistoryAsync(second.Value.InstrumentId);
        await using TradingEngineDbContext context = CreateContext();
        string[] applied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
        Assert.That(applied.Last(), Is.EqualTo(PreviousMigration));
        int oldIndex = await context.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS [Value] FROM sys.indexes WHERE name = {"UX_WatchedInstruments_Exchange_Symbol_QuoteCurrency"}").SingleAsync();
        Assert.That(oldIndex, Is.EqualTo(1));
    }

    [Test]
    public async Task MigrateAsync_DeletedDuplicate_UpgradesAndDowngradesWithoutChangingHistory()
    {
        await MigrateAsync(PreviousMigration);
        Result<WatchedInstrumentRegistrationReceipt> first = await AddAsync(Registration("DEMO-2", "XTEST", "USD"));
        Result<WatchedInstrumentRegistrationReceipt> second = await AddAsync(Registration("DEMO-2", "XTEST", "GBP"));
        await DeleteAsync(first.Value.InstrumentId);

        await MigrateAsync();
        Result<WatchedInstrumentRegistrationReceipt> duplicate = await AddAsync(Registration("DEMO-2", "XTEST", "EUR"));

        Assert.That(duplicate.Error.Code, Is.EqualTo(WatchedInstrumentErrors.DuplicateBusinessKey.Code));
        await AssertCountsAsync(2, 2, 2);
        await AssertHistoryAsync(first.Value.InstrumentId);
        await AssertHistoryAsync(second.Value.InstrumentId);
        await MigrateAsync(PreviousMigration);
        await AssertCountsAsync(2, 2, 2);
        await AssertHistoryAsync(first.Value.InstrumentId);
        await AssertHistoryAsync(second.Value.InstrumentId);
    }

    private async Task MigrateAsync(string? migration = null)
    {
        await using TradingEngineDbContext context = CreateContext();
        await context.GetService<IMigrator>().MigrateAsync(migration);
    }

    private async Task<Result<WatchedInstrumentRegistrationReceipt>> AddAsync(WatchedInstrumentRegistration registration)
    {
        await using TradingEngineDbContext context = CreateContext();
        SqlServerWatchedInstrumentStore store = new(context, _serializer);
        return await store.AddAsync(registration, CancellationToken.None);
    }

    private async Task DeleteAsync(Guid id)
    {
        await using TradingEngineDbContext context = CreateContext();
        SqlServerWatchedInstrumentStore store = new(context, _serializer);
        Result<WatchedInstrumentSettingsSnapshot> settings = await store.GetSettingsAsync(id, CancellationToken.None);
        Result<WatchedInstrumentBulkDeleteOutcome> deleted = await store.DeleteInstrumentsAsync(
            [new WatchedInstrumentDeleteItem(id, settings.Value.ConcurrencyToken)], Now + Duration.FromDays(1), CancellationToken.None);
        Assert.That(deleted.IsSuccess, Is.True);
    }

    private async Task AssertCountsAsync(int instruments, int rules, int revisions)
    {
        await using TradingEngineDbContext context = CreateContext();
        Assert.That(await context.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM WatchedInstruments").SingleAsync(), Is.EqualTo(instruments));
        Assert.That(await context.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM MonitoringRules").SingleAsync(), Is.EqualTo(rules));
        Assert.That(await context.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM MonitoringRuleRevisions").SingleAsync(), Is.EqualTo(revisions));
    }

    private async Task AssertHistoryAsync(Guid id)
    {
        await using TradingEngineDbContext context = CreateContext();
        string definition = await context.Database.SqlQuery<string>($"""
            SELECT CONVERT(nvarchar(max), r.DefinitionXml) AS [Value]
            FROM MonitoringRuleRevisions r JOIN MonitoringRules m ON m.Id = r.MonitoringRuleId
            WHERE m.WatchedInstrumentId = {id}
            """).SingleAsync();
        string expected = _serializer.Serialize(ChartAnalysisDefinition.Create(4, [], []).Value);
        Assert.That(System.Xml.Linq.XElement.Parse(definition).ToString(), Is.EqualTo(System.Xml.Linq.XElement.Parse(expected).ToString()));
    }

    private TradingEngineDbContext CreateContext()
    {
        SqlConnectionStringBuilder connection = new(_container.GetConnectionString()) { InitialCatalog = _database };
        DbContextOptions<TradingEngineDbContext> options = new DbContextOptionsBuilder<TradingEngineDbContext>()
            .UseSqlServer(connection.ConnectionString).Options;
        return new TradingEngineDbContext(options);
    }

    private static WatchedInstrumentRegistration Registration(string symbol, string exchange, string currency) => new(
        WatchedInstrument.Validate(symbol, exchange, currency, 60).Value,
        MonitoringState.Configured, Now, ChartAnalysisDefinition.Create(4, [], []).Value);
}
