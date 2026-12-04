using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using TradingEngine.Api;
using TradingEngine.Api.Authentication;
using TradingEngine.Api.Diagnostics;
using TradingEngine.Api.MonitoringRules;
using TradingEngine.Api.Notifications;
using TradingEngine.Api.PriceCollection;
using TradingEngine.Api.PriceObservations;
using TradingEngine.Api.Recommendations;
using TradingEngine.Api.RateLimiting;
using TradingEngine.Api.Session;
using TradingEngine.Api.Signals;
using TradingEngine.Api.WatchedInstruments;
using TradingEngine.Api.WeeklyReports;
using TradingEngine.Infrastructure;
using TradingEngine.Infrastructure.MarketData;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

string? connectionString = builder.Configuration.GetConnectionString("TradingEngine");

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:TradingEngine is not configured. For local development set the " +
        "passwordless Azure Dev connection string via 'dotnet user-secrets' or the " +
        "ConnectionStrings__TradingEngine environment variable on the Rider run configuration " +
        "(see docs/rider-local-azure-dev.md). Deployed instances receive it from the App " +
        "Service ConnectionStrings__TradingEngine application setting.");
}

builder.Services
    .AddApiDiagnostics(builder.Configuration, builder.Environment.EnvironmentName, connectionString)
    .AddEasyAuth(builder.Configuration)
    .AddApiRateLimiting(builder.Configuration)
    .AddSystemClock()
    .AddWatchedInstruments()
    .AddMonitoringRules()
    .AddPriceObservations()
    .AddSignals()
    .AddTradingEngineInfrastructure(connectionString)
    .AddEtoroMarketData(builder.Configuration)
    .AddPriceCollection(builder.Configuration)
    .AddRecommendations(builder.Configuration)
    .AddNotifications(builder.Configuration)
    .AddWeeklyReports(builder.Configuration);

WebApplication app = builder.Build();

app.UseExceptionHandler(handler =>
    handler.Run(context =>
        ApiProblemDetails.InternalError(
                System.Diagnostics.Activity.Current?.Id ?? context.TraceIdentifier)
            .ExecuteAsync(context)));

app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/health/database")
        || context.Request.Path.StartsWithSegments("/health/price-collection"),
    branch => branch.UseMiddleware<DatabaseProbeKeyMiddleware>());

app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api"),
    branch =>
    {
        branch.UseMiddleware<EasyAuthPrincipalMiddleware>();
        branch.UseMiddleware<FetchSiteGuardMiddleware>();
    });

app.UseBlazorFrameworkFiles();
app.UseStaticFiles();

app.UseRateLimiter();

app.MapHealthChecks(
        "/health",
        new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("database") is false
                && check.Tags.Contains("price-collection") is false,
            ResponseWriter = HealthResponseWriter.WriteAsync
        })
    .AllowAnonymous()
    .DisableRateLimiting();

app.MapHealthChecks(
        "/health/database",
        new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("database"),
            ResponseWriter = HealthResponseWriter.WriteAsync
        })
    .AllowAnonymous();

app.MapHealthChecks(
        "/health/price-collection",
        new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("price-collection"),
            ResponseWriter = PriceCollectionHealthResponseWriter.WriteAsync
        })
    .AllowAnonymous();

app.MapGet(
        "/version",
        (ApplicationVersionProvider versionProvider, IConfiguration configuration) =>
            TypedResults.Ok(versionProvider.GetCurrent() with
            {
                DeploymentEnvironment = configuration["Deployment:Environment"] switch
                {
                    "dev" => "Development",
                    "prod" => "Production",
                    _ => "Unknown"
                }
            }))
    .AllowAnonymous()
    .DisableRateLimiting();

app.MapGet("/auth-check", () => TypedResults.NoContent())
    .DisableRateLimiting();

app.MapWatchedInstrumentEndpoints();
app.MapMonitoringRuleEndpoints();
app.MapPriceObservationEndpoints();
app.MapSessionEndpoints();
app.MapSignalEndpoints();
app.MapWeeklyReportEndpoints();

HttpMethodMetadata getAndHeadOnly = new([HttpMethods.Get, HttpMethods.Head]);

app.MapFallback("/api/{*path}", () => TypedResults.NotFound())
    .WithMetadata(getAndHeadOnly);
app.MapFallback("/.auth/{*path}", () => TypedResults.NotFound())
    .WithMetadata(getAndHeadOnly);
app.MapFallback("/health/{*path}", () => TypedResults.NotFound())
    .WithMetadata(getAndHeadOnly);
app.MapFallbackToFile("index.html")
    .AllowAnonymous()
    .DisableRateLimiting()
    .WithMetadata(getAndHeadOnly);

app.Run();
