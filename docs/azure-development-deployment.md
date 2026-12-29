# Azure development deployment

This document describes how to build, validate, deploy and tear down the minimal TradingEngine development platform defined in `infra/`.

The deployment creates a dedicated development resource group containing a low-cost Linux App Service Plan and a Web App that hosts the existing `TradingEngine.Api` shell, plus a workspace-based Application Insights component and its Log Analytics workspace for observability (issue #36; see [Observability for the development API](observability.md)). No Key Vault or trading infrastructure is provisioned. Since issue #38 the Web App is protected by App Service Easy Auth with Microsoft Entra ID; see [Entra ID Easy Auth for the deployed API](easy-auth-entra-id.md).

Azure SQL infrastructure (a logical server and a free-offer serverless database) is enabled for the development environment: `provisionAzureSql` is `true` in `dev.bicepparam` since issue #35, so the next deployment creates the SQL resources and sets the `ConnectionStrings__TradingEngine` app setting on the Web App. The Entra administrator parameters are supplied at deploy time and never committed. See [Azure SQL development database](azure-sql-development-database.md) and the [operations runbook](azure-sql-operations-runbook.md).

## Prerequisites

- Azure CLI **2.48.1 or later**. SCM basic authentication is disabled on the Web App, so `az webapp deploy` must authenticate with Microsoft Entra; earlier CLI versions can fall back to basic credentials and fail.
- Bicep CLI (`az bicep install` if `az bicep version` fails).
- An Azure account with permission to create resource groups and App Service resources in the target subscription.
- .NET 11 SDK for publishing the API.

## Select and verify the subscription

Choose the intended subscription explicitly and verify it before running any deployment command. Substitute your own subscription name or ID; do not commit a real subscription ID to this repository.

```powershell
$subscription = '<subscription-name-or-id>'

az login
az account set --subscription $subscription
az account show --subscription $subscription --output table
```

Confirm the displayed subscription is the intended development subscription before continuing.

## Cost and approval

The development App Service Plan uses the paid **B1 Linux** tier and incurs charges while it exists, including when the application is idle.

Before provisioning:

- Verify the current price for B1 in the configured Azure region.
- Confirm that subscription cost budgets and alerts are configured.
- Confirm that the expected ongoing cost is acceptable.

Deleting the generated development resource group removes the App Service Plan and stops its ongoing compute charge.

## Verify the .NET Linux runtime

Confirm that App Service offers the .NET 11 Linux runtime before deploying:

```powershell
$runtimes = az webapp list-runtimes --os-type linux | ConvertFrom-Json

$runtimeConfigs = @($runtimes | ForEach-Object {
    if ($_ -is [string]) { $_ } else { $_.config }
})

if (-not ($runtimeConfigs -match '^(DOTNET|DOTNETCORE)[:|]11(\.0)?$')) {
    throw '.NET 11 is not available.'
}
```

The CLI may return strings or objects with a `config` field. The check accepts both the current and legacy .NET runtime names. Stop if .NET 11 is unavailable.

### First .NET 11 deployment

Development infrastructure sets `linuxFxVersion` to `dotnet|11`. The app workflow waits for that setting before deploying the framework-dependent package. Allow for a brief interruption while App Service switches runtimes. If the check times out, verify the infrastructure run and rerun the app deployment from the same commit. Check `/health`, `/version` and signed-in access to saved prices.

Both environments target `dotnet|11`. Coordinate the first Production runtime switch with the verified .NET 11 app release after applying compatible migrations. Allow for a restart. For rollback, restore the previous runtime (`DOTNETCORE|10.0`) and redeploy the matching .NET 10 package together. Keep the additive index. Reconcile the template before any further infrastructure deployment.

## Build and lint the Bicep

Use `--stdout` so the generated ARM JSON is not written into `infra/`. If a file is needed, output to the gitignored `artifacts/` directory instead.

```powershell
az bicep build --file infra/main.bicep --stdout | Out-Null
az bicep lint --file infra/main.bicep
```

## Preview changes with what-if

Run a subscription-level what-if against the dev parameters. This creates no resources. Use an explicit deployment name so `what-if`, `create` and `show` all refer to the same deployment.

```powershell
$deploymentName = 'tradingengine-dev'

az deployment sub what-if `
  --name $deploymentName `
  --subscription $subscription `
  --location ukwest `
  --template-file infra/main.bicep `
  --parameters infra/environments/dev.bicepparam
```

## Deploy

```powershell
az deployment sub create `
  --name $deploymentName `
  --subscription $subscription `
  --location ukwest `
  --template-file infra/main.bicep `
  --parameters infra/environments/dev.bicepparam `
  --parameters sqlEntraAdminLogin='<entra-admin-display-name>' `
  --parameters sqlEntraAdminObjectId='<entra-admin-object-id>' `
  --parameters sqlEntraAdminPrincipalType='User'
```

The Entra administrator parameters are required because `provisionAzureSql` is `true`; supply them at the command line and never commit them.

The deployment outputs the resource group name, Web App name, default hostname and Managed Identity principal ID. Capture them for the publish step:

```powershell
$outputs = az deployment sub show `
  --name $deploymentName `
  --subscription $subscription `
  --query properties.outputs -o json | ConvertFrom-Json
$webAppName = $outputs.webAppName.value
$resourceGroupName = $outputs.resourceGroupName.value
$hostName = $outputs.defaultHostName.value
```

## Publish the API

Publish `TradingEngine.Api`, stamping the build with the current commit so `/version` identifies the deployed commit, then deploy the package to the Web App:

```powershell
$commitSha = git rev-parse HEAD

dotnet publish src/TradingEngine.Api/TradingEngine.Api.csproj `
  --configuration Release `
  -p:SourceRevisionId=$commitSha `
  --output ./artifacts/api

Compress-Archive -Path ./artifacts/api/* -DestinationPath ./artifacts/api.zip -Force

az webapp deploy `
  --resource-group $resourceGroupName `
  --name $webAppName `
  --subscription $subscription `
  --src-path ./artifacts/api.zip `
  --type zip
```

`az webapp deploy` authenticates with Microsoft Entra because SCM basic authentication is disabled on the Web App.

## Verify the endpoints

`/health` and `/version` remain anonymously reachable by policy (they are Easy Auth `excludedPaths` returning non-sensitive payloads); every other path requires an owner token — see [Entra ID Easy Auth for the deployed API](easy-auth-entra-id.md).

```powershell
Invoke-RestMethod "https://$hostName/health"
Invoke-RestMethod "https://$hostName/version"
```

`/health` should report a healthy status and `/version` should return the deployed application version. Record the version value against the deployment. If `/version` keeps reporting the previous commit after a deploy, do not retry indefinitely — the site is still serving the old build (failed startup or a zip deploy that did not restart the app); see [diagnosing a stale `/version`](local-and-deployed-verification.md#diagnosing-a-stale-version).

## Teardown

**Full platform teardown** — when deliberately removing the entire development platform, delete only the generated development resource group. This removes the App Service Plan, Web App, Managed Identity and (if it has ever been provisioned) the Azure SQL server and database, and nothing else.

```powershell
az group delete --name $resourceGroupName --subscription $subscription --yes --no-wait
```

**SQL-only teardown** — to remove only the Azure SQL database and logical server while preserving the App Service, delete those two resources explicitly; see [Azure SQL development database](azure-sql-development-database.md#rollback-and-teardown). Do not delete the resource group for this purpose.

Note that an incremental Bicep deployment does not delete a resource merely because its module is removed or disabled — teardown of provisioned SQL resources is always an explicit `az sql` delete.

## Notes

- The Web App name is generated with `uniqueString` so it is globally unique without committing subscription IDs or live identifiers.
- The Web App runs the `dotnet|11` Linux runtime, matching the repository's .NET 11 target, with an explicit `appCommandLine` of `dotnet TradingEngine.Api.dll` so startup does not depend on platform entry-point detection for the published layout.
- HTTPS only, minimum TLS 1.2, FTPS disabled, `alwaysOn` enabled and `/health` configured as the App Service health-check path.
- FTP and SCM basic publishing credentials are disabled; deployments must use Microsoft Entra authentication.
- A system-assigned Managed Identity is enabled for Azure SQL access; its principal ID is exported as the `managedIdentityPrincipalId` deployment output. The contained-user bootstrap that maps it into the database is documented in the [operations runbook](azure-sql-operations-runbook.md) and runs once after the SQL deployment.
- The Web App's application-settings collection is owned by Bicep (`app-service.bicep` emits a `Microsoft.Web/sites/config` resource when SQL is enabled, which replaces the whole collection). It currently owns `ConnectionStrings__TradingEngine` — non-secret, `Authentication=Active Directory Default` uses the managed identity — `Diagnostics__DatabaseProbeKey`, a shared key gating `/health/database`, and `APPLICATIONINSIGHTS_CONNECTION_STRING`, resolved from the Application Insights resource during deployment and passed as a `@secure` parameter. The API exposes `/health` (anonymous platform probe, never touches SQL) and `/health/database` (explicit readiness check requiring the `X-Database-Probe-Key` header).
- The `appServicePlanFreeOfferExpirationTime` parameter preserves the subscription-assigned temporary App Service Plan free offer already present on the plan (`2026-10-15T17:51:00` for dev, matching the live value reported by what-if). Without it, a deployment would remove the expiry. Reassess the parameter after the offer expires.
- `configureEntraAuth` enables App Service Easy Auth (issue #38): a dedicated user-assigned managed identity backs the Entra app registration through a federated credential (no client secret), the issuer is pinned to the single deployment tenant and `defaultAuthorizationPolicy.allowedPrincipals.identities` restricts access to the owner allowlist supplied at deploy time. The app registration client ID and allowlist are deploy-time secrets, never committed.
- Issue #36 adds `modules/monitoring.bicep`: a `log-` Log Analytics workspace (`PerGB2018`, 30-day retention, a `0.1` GB daily ingestion cap) and a workspace-based `appi-` Application Insights component. The cap is a safeguard against ingestion spikes, **not a cost bound or guaranteed monthly maximum**: per the [daily cap documentation](https://learn.microsoft.com/azure/azure-monitor/logs/daily-cap) collection cannot stop at exactly the cap, the overshoot is billed, and collection resumes at a workspace-specific reset hour that is not configurable. A `Microsoft.Web/sites/config` `logs` resource enables HTTP logs (7 days, 35 MB); its `applicationLogs.fileSystem` and `detailedErrorMessages` settings are Windows App Service features with no effect on the Linux plan, where container stdout/stderr is collected by the platform for Log stream and included as console logs under `/home/LogFiles` in `az webapp log download`. The infrastructure and application GitHub workflows run independently on merge; run the live checks in [Observability for the development API](observability.md) only after both have completed.
