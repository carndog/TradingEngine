using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace TradingEngine.Api.Diagnostics;

internal static class PriceCollectionHealthResponseWriter
{
    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.Headers.CacheControl = "no-store";
        HealthReportEntry entry = report.Entries["price-collection"];
        return context.Response.WriteAsJsonAsync(new
        {
            status = report.Status.ToString(),
            description = entry.Description,
            lastCollectedAtUtc = entry.Data.GetValueOrDefault("lastCollectedAtUtc"),
            ageSeconds = entry.Data.GetValueOrDefault("ageSeconds"),
            checkedAtUtc = entry.Data.GetValueOrDefault("checkedAtUtc"),
            maxAgeSeconds = entry.Data.GetValueOrDefault("maxAgeSeconds"),
            collectionEnabled = entry.Data.GetValueOrDefault("collectionEnabled")
        }, context.RequestAborted);
    }
}
