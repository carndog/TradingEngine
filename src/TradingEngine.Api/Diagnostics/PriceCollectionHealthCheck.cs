using Microsoft.Extensions.Diagnostics.HealthChecks;
using NodaTime;
using NodaTime.Text;
using TradingEngine.Application.PriceCollection;

namespace TradingEngine.Api.Diagnostics;

internal sealed class PriceCollectionHealthCheck(
    ILastCollectedPriceReader reader,
    IClock clock,
    PriceCollectionOptions collectionOptions,
    IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        int maximumAgeSeconds = configuration.GetValue("Diagnostics:PriceCollectionMaxAgeSeconds", 1800);
        Instant checkedAt = clock.GetCurrentInstant();
        Dictionary<string, object> data = new()
        {
            ["checkedAtUtc"] = InstantPattern.ExtendedIso.Format(checkedAt),
            ["maxAgeSeconds"] = maximumAgeSeconds,
            ["collectionEnabled"] = collectionOptions.Enabled
        };
        if (maximumAgeSeconds <= 0)
        {
            return HealthCheckResult.Unhealthy("Invalid freshness threshold.", data: data);
        }

        try
        {
            Instant? lastCollected = await reader.ReadAsync(cancellationToken);
            checkedAt = clock.GetCurrentInstant();
            data["checkedAtUtc"] = InstantPattern.ExtendedIso.Format(checkedAt);
            if (lastCollected is null)
            {
                return HealthCheckResult.Unhealthy("No saved prices.", data: data);
            }

            double ageSeconds = (checkedAt - lastCollected.Value).TotalSeconds;
            data["lastCollectedAtUtc"] = InstantPattern.ExtendedIso.Format(lastCollected.Value);
            data["ageSeconds"] = ageSeconds;
            if (collectionOptions.Enabled is false)
            {
                return HealthCheckResult.Unhealthy("Price collection is disabled.", data: data);
            }

            if (ageSeconds < 0)
            {
                return HealthCheckResult.Unhealthy("The saved collection timestamp is in the future.", data: data);
            }

            return ageSeconds > maximumAgeSeconds
                ? HealthCheckResult.Unhealthy("Saved prices are stale.", data: data)
                : HealthCheckResult.Healthy("A recent collected price is saved.", data);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("The saved price check failed.", data: data);
        }
    }
}
