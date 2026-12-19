# TradingEngine

TradingEngine is a public .NET project for building the generic infrastructure of a price-monitoring and trading system. It starts with instrument administration and read-only monitoring, then develops toward a message-driven Azure architecture, safe demo execution and historical replay.

The project deliberately separates reusable engineering from proprietary trading strategy. Strategy algorithms, meaningful parameters, private research, live configuration and sensitive operational information are not stored in this repository.

## Initial product

The first usable version will provide:

- A REST API for maintaining instruments, exchanges and monitoring status.
- A keyboard-focused web client for configuring watched instruments.
- Revision-controlled monitoring rules, including support and resistance regions, stored and validated by the API.
- Scheduled price collection that respects provider sampling and rate limits.
- Read-only signal detection and recommendation alerts.
- Stubbed or demo-only order execution until the relevant safety controls have been proven.

## Technical direction

The planned architecture includes:

- ASP.NET Core and .NET services.
- Entity Framework Core with Azure SQL as the operational system of record.
- Relational storage for core entities such as instruments, observations, signals, trade intents and executions.
- Revision-controlled [chart-analysis definitions](docs/chart-analysis-definition-xml.md) stored as versioned XML in Azure SQL, preserving the timeline of changes independently from API contracts.
- Azure Functions and Service Bus for the asynchronous processing pipeline.
- Managed Identity and Azure Key Vault for service authentication and secrets.
- Application Insights for logging, tracing and operational monitoring.
- Idempotency, concurrency control, reconciliation and auditable state changes.
- Infrastructure as code and automated build, test and deployment workflows.

Large historical datasets may later use separate archive storage, but they are not the canonical configuration store.

## Development

The solution targets .NET 11 and C# 15. Install the .NET 11 SDK (11.0.101 or later). `global.json` selects the latest installed stable .NET 11 feature band.

From the repository root:

```bash
dotnet restore TradingEngine.sln
dotnet build TradingEngine.sln --configuration Release --no-restore
dotnet test TradingEngine.sln --configuration Release --no-build
dotnet run --project src/TradingEngine.Api
```

The API serves the Blazor WebAssembly administration client at `/` alongside the REST endpoints under `/api`; browser reads and writes go through the same typed HTTP surface. Unknown `/api` paths return JSON problems rather than the client shell.

The API exposes three deployment-safe smoke-test endpoints:

- `GET /health`
- `GET /health/database` — database readiness check; requires the `X-Database-Probe-Key` header (returns 404 without it) and is independent of `/health` so platform probes never touch SQL
- `GET /version`

On the deployed App Service these three stay anonymously reachable by policy while every other path requires a Microsoft Entra ID owner token through Easy Auth; see [Entra ID Easy Auth for the deployed API](docs/easy-auth-entra-id.md). Administration endpoints are additionally protected by per-caller read/write rate budgets and a shared per-instance concurrency ceiling; see [Administration API rate and concurrency limits](docs/administration-rate-limiting.md).

For local requests in Rider, open `src/TradingEngine.Api/TradingEngine.Api.http`; the deployed-API checks live in `src/TradingEngine.Api/TradingEngine.Api.Deployed.http`. Rider connection setup, the repeatable walkthrough and Azure Dev cleanup are covered in [Local API in Rider against Azure Dev](docs/rider-local-azure-dev.md). To inspect a local request and its SQL spans in Grafana, see [Local Grafana from Rider](docs/observability.md#local-grafana-from-rider).

See [Solution boundaries and dependency rules](docs/architecture.md) for the Hexagonal Architecture conventions enforced by the architecture tests, and [Current configuration persistence](docs/current-configuration-persistence.md) for the EF Core SQL Server schema, migrations and integration testing.

Pushes to `main` are built, tested and deployed to the development App Service by GitHub Actions; see [GitHub Actions development deployment](docs/github-actions-development-deployment.md). The supporting Bicep infrastructure is validated and deployed by a separate workflow; see [GitHub Actions infrastructure deployment](docs/github-actions-infrastructure-deployment.md). Azure SQL infrastructure for the development database is provisioned through Bicep with a passwordless managed-identity connection; see [Azure SQL development database](docs/azure-sql-development-database.md) and the [operations runbook](docs/azure-sql-operations-runbook.md). Application Insights telemetry and App Service diagnostics for the deployed API are described in [Observability for the development API](docs/observability.md).

## Delivery roadmap

Work is organised into the following milestones:

- **M0 — Planning and project foundation**
- **M1 — Configuration foundation**
- **M2 — Read-only signal detection**
- **M3 — Messaging pipeline**
- **M4 — Demo execution**
- **M5 — Historical replay and backtesting**
- **M6 — Controlled go-live preparation**

See the [Trading Engine project](https://github.com/users/carndog/projects/1) and the repository milestones for the current plan and progress.

## Safety and public scope

Stub or demo execution is the safe default. Tests, examples, development environments and CI workflows must never submit real-money orders. Repository data must be synthetic or appropriately anonymised.

Any use of paid data services, provisioned Azure resources or live execution requires an explicit, reviewed decision. Live credentials, account identifiers, real allocations and proprietary strategy belong in a separate private repository or deployment context.

Read the [Public Scope and Data Integrity Policy](PUBLIC_SCOPE.md) before contributing or using an AI coding agent.

## Legacy implementation

The previous implementation may be consulted as reference material while rebuilding individual capabilities. This project starts afresh; legacy source code will not be imported wholesale into the public repository.

## Licence

This repository does not currently grant an open-source licence. Apache License 2.0 may be considered once the public infrastructure has matured.
