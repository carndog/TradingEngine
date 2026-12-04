using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NodaTime;
using NodaTime.Testing;
using TradingEngine.Api.Diagnostics;
using TradingEngine.Application.PriceCollection;

namespace TradingEngine.Api.IntegrationTests.Diagnostics;

[TestFixture]
public sealed class PriceCollectionHealthTests
{
    private static readonly Instant Now = Instant.FromUtc(2025, 1, 10, 12, 0);

    [TestCase(0, HealthStatus.Healthy)]
    [TestCase(1799, HealthStatus.Healthy)]
    [TestCase(1800, HealthStatus.Healthy)]
    [TestCase(1801, HealthStatus.Unhealthy)]
    [TestCase(432000, HealthStatus.Unhealthy)]
    [TestCase(-1, HealthStatus.Unhealthy)]
    public async Task CheckHealthAsync_SavedPriceAge_ReportsFreshness(int ageSeconds, HealthStatus expected)
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now - Duration.FromSeconds(ageSeconds) };
        PriceCollectionHealthCheck check = CreateCheck(reader);

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(expected));
            Assert.That(result.Data["ageSeconds"], Is.EqualTo((double)ageSeconds));
            Assert.That(reader.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task CheckHealthAsync_NoSavedPrice_ReturnsUnhealthy()
    {
        HealthCheckResult result = await CreateCheck(new StubLastCollectedPriceReader())
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
            Assert.That(result.Description, Is.EqualTo("No saved prices."));
        });
    }

    [Test]
    public async Task CheckHealthAsync_DisabledWithRecentSavedPrice_ReturnsUnhealthy()
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now };

        HealthCheckResult result = await CreateCheck(reader, enabled: false)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
        Assert.That(result.Data.ContainsKey("lastCollectedAtUtc"), Is.True);
    }

    [Test]
    public async Task CheckHealthAsync_DatabaseFailure_DoesNotExposeException()
    {
        StubLastCollectedPriceReader reader = new() { Failure = new InvalidOperationException("synthetic-secret") };

        HealthCheckResult result = await CreateCheck(reader).CheckHealthAsync(new HealthCheckContext());

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
            Assert.That(result.Exception, Is.Null);
            Assert.That(result.Description, Is.EqualTo("The saved price check failed."));
        });
    }

    [Test]
    public void CheckHealthAsync_Cancelled_PropagatesCancellation()
    {
        StubLastCollectedPriceReader reader = new() { Failure = new OperationCanceledException() };

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await CreateCheck(reader).CheckHealthAsync(new HealthCheckContext()));
    }

    [TestCase(0)]
    [TestCase(-1)]
    public async Task CheckHealthAsync_InvalidThreshold_FailsWithoutReadingDatabase(int threshold)
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now };

        HealthCheckResult result = await CreateCheck(reader, threshold: threshold)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
        Assert.That(reader.Calls, Is.Zero);
    }

    [Test]
    public async Task CheckHealthAsync_ConfiguredThreshold_UsesConfiguredValue()
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now - Duration.FromSeconds(121) };

        HealthCheckResult result = await CreateCheck(reader, threshold: 120)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.That(result.Status, Is.EqualTo(HealthStatus.Unhealthy));
        Assert.That(result.Data["maxAgeSeconds"], Is.EqualTo(120));
    }

    [TestCase(null)]
    [TestCase("incorrect")]
    public async Task HealthPriceCollection_InvalidKey_DoesNotQueryPrices(string? key)
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now };
        using WebApplicationFactory<Program> factory = CreateFactory(reader);
        using HttpClient client = factory.CreateClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Database-Probe-Key", key);
        }

        HttpResponseMessage response = await client.GetAsync("/health/price-collection");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(reader.Calls, Is.Zero);
    }

    [TestCase(60, HttpStatusCode.OK, "Healthy")]
    [TestCase(432000, HttpStatusCode.ServiceUnavailable, "Unhealthy")]
    public async Task HealthPriceCollection_ValidKey_ReportsSavedTimestamp(int age, HttpStatusCode status, string health)
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now - Duration.FromSeconds(age) };
        using WebApplicationFactory<Program> factory = CreateFactory(reader);
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Database-Probe-Key", "synthetic-probe-key");

        HttpResponseMessage response = await client.GetAsync("/health/price-collection");
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(status));
            Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(body.RootElement.GetProperty("status").GetString(), Is.EqualTo(health));
            Assert.That(body.RootElement.GetProperty("ageSeconds").GetDouble(), Is.EqualTo(age));
            Assert.That(body.RootElement.GetProperty("lastCollectedAtUtc").GetString(), Is.Not.Null);
            Assert.That(reader.Calls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Health_CollectorFailure_RemainsLivenessOnly()
    {
        StubLastCollectedPriceReader reader = new() { Failure = new InvalidOperationException() };
        using WebApplicationFactory<Program> factory = CreateFactory(reader);
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/health");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(reader.Calls, Is.Zero);
    }

    [Test]
    public async Task HealthPriceCollection_DatabaseFailure_ReturnsSanitisedUnavailableResponse()
    {
        StubLastCollectedPriceReader reader = new() { Failure = new InvalidOperationException("synthetic-secret") };
        using WebApplicationFactory<Program> factory = CreateFactory(reader);
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Database-Probe-Key", "synthetic-probe-key");

        HttpResponseMessage response = await client.GetAsync("/health/price-collection");
        string body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(body, Does.Not.Contain("synthetic-secret"));
    }

    [Test]
    public async Task HealthPriceCollection_MissingProbeConfiguration_DoesNotReadPrices()
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now };
        using WebApplicationFactory<Program> factory = CreateFactory(reader).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Diagnostics:DatabaseProbeKey"] = null })));
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Database-Probe-Key", "synthetic-probe-key");

        HttpResponseMessage response = await client.GetAsync("/health/price-collection");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(reader.Calls, Is.Zero);
    }

    [Test]
    public async Task HealthPriceCollection_ProbeBudgetExhausted_DoesNotRepeatDatabaseQuery()
    {
        StubLastCollectedPriceReader reader = new() { LastCollected = Now };
        using WebApplicationFactory<Program> factory = CreateFactory(reader).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["RateLimiting:DatabaseProbePermitLimit"] = "1" })));
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Database-Probe-Key", "synthetic-probe-key");

        HttpResponseMessage first = await client.GetAsync("/health/price-collection");
        HttpResponseMessage second = await client.GetAsync("/health/price-collection");

        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(reader.Calls, Is.EqualTo(1));
    }

    private static PriceCollectionHealthCheck CreateCheck(
        StubLastCollectedPriceReader reader, bool enabled = true, int threshold = 1800)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Diagnostics:PriceCollectionMaxAgeSeconds"] = threshold.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }).Build();
        return new PriceCollectionHealthCheck(reader, new FakeClock(Now),
            new PriceCollectionOptions { Enabled = enabled }, configuration);
    }

    private static WebApplicationFactory<Program> CreateFactory(StubLastCollectedPriceReader reader)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSyntheticConnectionString();
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Diagnostics:DatabaseProbeKey"] = "synthetic-probe-key" }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILastCollectedPriceReader>();
                services.AddSingleton<ILastCollectedPriceReader>(reader);
                services.RemoveAll<IClock>();
                services.AddSingleton<IClock>(new FakeClock(Now));
                services.RemoveAll<PriceCollectionOptions>();
                services.AddSingleton(new PriceCollectionOptions { Enabled = true });
            });
        });
    }
}
