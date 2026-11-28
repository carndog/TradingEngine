# Azure SQL operations runbook

This runbook covers the one-time bootstrap and the recurring operations for the development Azure SQL database provisioned under issue #35. It is portal-first: each step names the portal blade to use, with PowerShell/Azure CLI equivalents afterwards. All commands use placeholders; never commit live values.

**Order of operations:** cost approval → merge/deploy infrastructure → contained-user bootstrap → migration identity setup → run the migration workflow → smoke test → remove temporary firewall rules → cost monitoring.

## 1. Cost approval gate

The current development tier and conversion checks are in [Azure SQL development database](azure-sql-development-database.md). The following checks describe the original free-offer provisioning under issue #35.

Issue #35 requires Jason's explicit cost approval **immediately before** the deployment that provisions SQL. Before approving, review:

- The pull-request what-if summary (the merge preview shows the SQL server, database and `ConnectionStrings__TradingEngine` app setting being created).
- The free-offer settings in `infra/modules/sql-database.bicep`: `useFreeLimit: true`, `freeLimitExhaustionBehavior: 'AutoPause'` — the database pauses at the monthly free limit and can never bill overage.
- Free-offer eligibility for `ukwest` on the target subscription (up to 10 free-offer General Purpose databases per subscription) and `Microsoft.Sql` resource provider registration:

```powershell
az provider show --namespace Microsoft.Sql --query registrationState -o tsv
az provider register --namespace Microsoft.Sql   # only if not registered
```

## 2. Deploy infrastructure

Merging the issue-35 pull request triggers `Deploy development infrastructure`, which creates the logical server, the free-offer database and the `ConnectionStrings__TradingEngine` app setting on the Web App. The Entra administrator values come from the `development` environment secrets (`AZURE_SQL_ENTRA_ADMIN_*`); they are never committed.

Capture the deployment outputs (server FQDN, database name, Web App managed identity principal ID) from the workflow summary, or:

```powershell
$outputs = az deployment sub show `
  --name <deployment-name> `
  --subscription <subscription-id> `
  --query properties.outputs -o json | ConvertFrom-Json
```

## 3. Contained-user bootstrap (portal-first)

Bicep cannot create contained database users — that is a data-plane operation performed once by the Entra SQL administrator.

1. **Inspect identities.** In the portal, open the SQL server → **Microsoft Entra ID** blade to confirm the configured administrator. Open the Web App → **Identity** → **System assigned** to confirm the managed identity is on; its object (principal) ID matches the `managedIdentityPrincipalId` deployment output. The Web App's system-assigned identity has an Entra principal (object) ID and an application (client) ID. When the principal name is unique, use the Web App name (`app-tradingengine-dev-<suffix>`) as the SQL contained user name.
2. **Allow your operator IP.** The server allows Azure services only. Portal: SQL server → **Networking** → add your client IP. CLI equivalent (remove it afterwards — see step 7):

```powershell
az sql server firewall-rule create `
  --resource-group rg-tradingengine-dev `
  --server <sql-server-name> `
  --name operator-bootstrap `
  --start-ip-address <operator-ip> --end-ip-address <operator-ip>
```

3. **Connect as the Entra SQL administrator.** Portal: database → **Query editor** → sign in with Microsoft Entra. Or Azure Data Studio / `sqlcmd -S <fqdn> -d <database> --authentication-method ActiveDirectoryDefault`.
4. **Create the Web App contained user** with data-plane roles only:

```sql
CREATE USER [app-tradingengine-dev-<suffix>] FROM EXTERNAL PROVIDER;
ALTER ROLE db_datareader ADD MEMBER [app-tradingengine-dev-<suffix>];
ALTER ROLE db_datawriter ADD MEMBER [app-tradingengine-dev-<suffix>];
```

If an alias is needed, create it with `FROM EXTERNAL PROVIDER WITH OBJECT_ID = '<web-app-principal-id>'` and grant the roles to that alias. In the current development database, the verified alias ends in `-runtime`. For application principals, the GUID obtained with `CAST(sid AS uniqueidentifier)` can be the application (client) ID rather than the principal (object) ID; compare it with the Enterprise application's Application ID. Do **not** grant `db_owner` or `db_ddladmin` to the Web App identity — the runtime must not change schema.

5. **Create the migration identity contained user** (after step 4 creates the Entra application):

```sql
CREATE USER [tradingengine-github-migration-development] FROM EXTERNAL PROVIDER;
ALTER ROLE db_ddladmin ADD MEMBER [tradingengine-github-migration-development];
ALTER ROLE db_datareader ADD MEMBER [tradingengine-github-migration-development];
ALTER ROLE db_datawriter ADD MEMBER [tradingengine-github-migration-development];
```

`db_ddladmin` + `db_datareader` + `db_datawriter` is the minimum workable set for EF Core migrations: DDL for schema changes, write for the `__EFMigrationsHistory` insert, read for history and metadata queries. Do not grant `db_owner`.

## 4. Migration identity setup (one-time)

Migrations run through `.github/workflows/migrate-development-database.yml`, which is `workflow_dispatch`-only, restricted to `main`, and bound to a protected GitHub environment. It builds an EF Core migration bundle (never committed) and runs it as a dedicated Entra service principal over OIDC — never at application startup, never on push, never as part of app deployment.

Azure resource roles and SQL permissions are deliberately distinct: the identity needs ARM access only to manage a temporary firewall rule, and SQL permissions only inside the database.

### 4.1 Entra application and federated credential

Portal: **Microsoft Entra ID → App registrations → New registration** named `tradingengine-github-migration-development`, then **Certificates & secrets → Federated credentials → Add credential** → *Other issuer*. Enter these values explicitly: the GitHub Actions preset may generate a name-only subject without the immutable repository IDs:

- **Issuer**: `https://token.actions.githubusercontent.com`
- **Audience**: `api://AzureADTokenExchange`
- **Subject**: `repo:carndog@7319736/TradingEngine@1349997095:environment:development-database-migration`

CLI equivalent:

```powershell
$migrationAppId = az ad app create `
  --display-name 'tradingengine-github-migration-development' `
  --query appId -o tsv
$migrationSpObjectId = az ad sp create --id $migrationAppId --query id -o tsv

$credPath = Join-Path $env:TEMP 'migration-federated-credential.json'
@{
    name = 'github-development-database-migration'
    issuer = 'https://token.actions.githubusercontent.com'
    subject = 'repo:carndog@7319736/TradingEngine@1349997095:environment:development-database-migration'
    audiences = @('api://AzureADTokenExchange')
} | ConvertTo-Json -Depth 3 | Set-Content -Path $credPath -Encoding ascii

az ad app federated-credential create --id $migrationAppId --parameters $credPath
Remove-Item $credPath
```

### 4.2 ARM role: firewall-rule management only

The workflow lists SQL servers in `rg-tradingengine-dev`, verifies the named database (`az sql db show`), and adds/removes a temporary firewall rule for the runner IP. Make the custom role assignable at the development resource group and assign it to the migration principal at that resource group scope, with only these five SQL management actions:

```powershell
$resourceGroupId = az group show `
  --name rg-tradingengine-dev `
  --query id -o tsv

$rolePath = Join-Path $env:TEMP 'migration-firewall-role.json'
@{
    Name = 'TradingEngine migration firewall manager'
    Description = 'Create and delete firewall rules on the development SQL server for migration runs.'
    AssignableScopes = @($resourceGroupId)
    Actions = @(
        'Microsoft.Sql/servers/read'
        'Microsoft.Sql/servers/databases/read'
        'Microsoft.Sql/servers/firewallRules/read'
        'Microsoft.Sql/servers/firewallRules/write'
        'Microsoft.Sql/servers/firewallRules/delete'
    )
    NotActions = @()
} | ConvertTo-Json -Depth 3 | Set-Content -Path $rolePath -Encoding ascii

az role definition create --role-definition $rolePath
Remove-Item $rolePath

az role assignment create `
  --assignee-object-id $migrationSpObjectId `
  --assignee-principal-type ServicePrincipal `
  --role 'TradingEngine migration firewall manager' `
  --scope $resourceGroupId
```

### 4.3 GitHub environment

**Settings → Environments → New environment** named `development-database-migration`:

- **Required reviewers**: add at least one reviewer — every migration run is human-approved before an Azure token is issued.
- **Deployment branches and tags**: restrict to `main` only.
- Secrets: `AZURE_MIGRATION_CLIENT_ID` (the app/client ID above), `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`.

Separately, the `development` and `development-infrastructure-preview` environments each need an `AZURE_DATABASE_PROBE_KEY` secret — a generated shared key that Bicep publishes as the `Diagnostics__DatabaseProbeKey` app setting. It gates `/health/database` so anonymous internet requests cannot wake the serverless database or consume its free allowance; the smoke test in step 6 supplies it as the `X-Database-Probe-Key` header.

### 4.4 Contained SQL user

Created in step 3.5 above. The contained user name is the service principal display name, `tradingengine-github-migration-development`.

## 5. Run the migration

**Actions → Migrate development database → Run workflow** from `main`. The run resolves the server and database names, adds a temporary firewall rule for the runner, restores the infrastructure project and builds `efbundle` from the #44 migration, then applies it with `Authentication=Active Directory Default` (the OIDC workload identity). The cleanup step attempts to remove the firewall rule even on failure; verify it is absent as described in step 7.

## 6. Smoke test and verification

After provisioning, bootstrap and migration:

```powershell
# Database service objective and Entra-only authentication
az sql db show --name <database-name> --server <sql-server-name> `
  --resource-group rg-tradingengine-dev `
  --query "{status:status, objective:currentServiceObjectiveName, capacity:sku.capacity, maxBytes:maxSizeBytes}"
az sql server show --name <sql-server-name> --resource-group rg-tradingengine-dev `
  --query "{entraOnly:properties.administrators.azureADOnlyAuthentication, tls:properties.minimalTlsVersion}"

# Applied migration (connect as the Entra admin)
# SELECT * FROM __EFMigrationsHistory ORDER BY MigrationId;

# Managed-identity connectivity — the deployed API readiness check.
# /health/database is not anonymous: it requires the X-Database-Probe-Key header
# matching the Diagnostics__DatabaseProbeKey app setting (the AZURE_DATABASE_PROBE_KEY
# environment secret). Without the key it returns 404; /health stays Healthy regardless.
Invoke-RestMethod "https://<web-app-hostname>/health/database" `
  -Headers @{ 'X-Database-Probe-Key' = '<probe-key>' }
# Expect {"status":"Healthy"}.
```

**Negative check:** connect with an identity that has no contained database user (for example a second test Entra account or a service principal without a `CREATE USER` entry). The connection must fail with a login/permission error — Entra-only authentication plus contained users means no network path alone grants access.

## 7. Remove temporary firewall rules

Delete the operator rule from step 3 (portal: SQL server → **Networking**, or CLI). The workflow removes its own runner rule automatically; verify none remain:

```powershell
az sql server firewall-rule list `
  --resource-group rg-tradingengine-dev --server <sql-server-name> -o table
# Only AllowAllWindowsAzureIps (0.0.0.0) should remain.
az sql server firewall-rule delete `
  --resource-group rg-tradingengine-dev --server <sql-server-name> --name operator-bootstrap
```

## 8. Database-only teardown

Removes SQL while preserving the App Service Plan and Web App. Note the Web App keeps its `ConnectionStrings__TradingEngine` setting and `/health/database` will report Unhealthy until the next infrastructure deployment reconciles it.

```powershell
az sql db delete --name <database-name> --server <sql-server-name> `
  --resource-group rg-tradingengine-dev --yes
az sql server delete --name <sql-server-name> `
  --resource-group rg-tradingengine-dev --yes
```

Do **not** delete `rg-tradingengine-dev` — it contains the App Service. Incremental Bicep deployments never delete resources, so disabling `provisionAzureSql` alone does not remove SQL.

## 9. Cost monitoring

For Basic, monitor DTU percentage, allocated data storage and the SQL database charge in Cost Management. The following allowance checks apply only to databases on the free serverless offer.

- Portal: database → **Metrics** → the **Free amount remaining** metric shows monthly vCore-seconds left. Create a free alert rule at 10,000 vCore-seconds (10%) remaining.
- The 100,000 vCore-second and 32 GB allowances reset each calendar month; `AutoPause` means exhaustion pauses the database rather than billing.
- Disconnect query tools when finished — open connections prevent auto-pause and consume the allowance.
- Keep the subscription budget and cost alerts from the App Service deployment active; the SQL free offer should produce zero SQL line items.

## 10. Coordinated schema/application cutover

Some migrations are write-incompatible with the running application. The `MonitoringRuleRevisionHistory` migration creates the monitoring-rule tables and backfills `ChartAnalysisDefinitions` into them **once**, inside the migration itself; EF records it in `__EFMigrationsHistory` and never re-runs it. The schema and the application therefore have to change together:

- Deploying the new application first fails because the tables do not exist.
- Letting the old application keep running after the migration is worse: it registers instruments only into the legacy table. Those registrations are invisible to the new model, and rerunning the migration workflow cannot pick them up because the migration is already marked applied.

Perform the whole cutover in one coordinated window. Freeze `main` for the duration: nothing else may merge or push to `main` between steps 1 and 10.

1. **Freeze `main` and hold automatic deployment.** In the repository set **Settings → Secrets and variables → Actions → Variables** `DEPLOYMENT_HOLD` = `true` **before** merging the incompatible change. `DEPLOYMENT_HOLD` only skips the `Deploy to development` job — on `main` pushes and on manual `workflow_dispatch` runs alike. It does not pause the running application, and nothing is queued: clearing the variable does not trigger a deployment.
2. **Merge the change and record the cutover commit.** Merge normally; the merge run builds and tests while `Deploy to development` shows as skipped. Record the exact commit to cut over:

   ```powershell
   git rev-parse origin/main
   ```

   Every later step uses this SHA: the migration workflow run and the deployment run must both show it in their **Commit** link before you proceed.
3. **Quiesce application writes.** Stop the Web App and wait until it reports `Stopped`:

   ```powershell
   az webapp stop --name <web-app-name> --resource-group rg-tradingengine-dev
   az webapp show --name <web-app-name> --resource-group rg-tradingengine-dev --query state --output tsv
   ```

   Stopping lets in-flight requests drain, but issuing the command does not prove every in-flight registration committed — the baseline queries below establish the real state. Allow outstanding database work to settle, then record the pre-cutover counts:

   ```sql
   SELECT COUNT(*) FROM WatchedInstruments;
   SELECT COUNT(*) FROM ChartAnalysisDefinitions;
   ```

4. **Apply the reviewed migration.** Run **Actions → Migrate development database → Run workflow** from `main` (see section 5). Confirm the run's **Commit** is the SHA recorded in step 2 before it applies anything. The `development-database-migration` environment approval still applies.
5. **Verify the backfill before the app serves again.** Connect through the temporary firewall rule (section 3, step 2). The first two queries must return no rows, and all three counts in the third must equal the `ChartAnalysisDefinitions` baseline from step 3:

   ```sql
   -- a) Every instrument with a legacy definition gained a rule
   SELECT w.Id FROM WatchedInstruments w
   JOIN ChartAnalysisDefinitions d ON d.WatchedInstrumentId = w.Id
   WHERE NOT EXISTS (
       SELECT 1 FROM MonitoringRules m WHERE m.WatchedInstrumentId = w.Id);

   -- b) Every rule has at least one committed revision
   SELECT m.Id FROM MonitoringRules m
   WHERE NOT EXISTS (
       SELECT 1 FROM MonitoringRuleRevisions r
       WHERE r.MonitoringRuleId = m.Id AND r.EffectiveFrom IS NOT NULL);

   -- c) Exactly one open-ended committed revision per rule, with provenance
   SELECT
       (SELECT COUNT(*) FROM MonitoringRules) AS Rules,
       (SELECT COUNT(*) FROM MonitoringRuleRevisions) AS Revisions,
       (SELECT COUNT(*) FROM MonitoringRuleRevisions
        WHERE RevisionNumber = 1 AND EffectiveTo IS NULL
          AND CreatedBy = N'migration-20261003150626') AS InitialCommitted;
   ```

6. **Deploy the matching application build.** Clear `DEPLOYMENT_HOLD` (set it `false` or delete it), then run **Actions → Deploy development → Run workflow** from `main` and confirm the run's **Commit** is the step-2 SHA. Keep the Web App stopped while `Deploy to App Service` runs: the step talks to the SCM endpoint, which stays reachable on a stopped app, so the new package lands while the old build cannot serve writes. The `Verify health endpoint` and `Verify version endpoint` steps then poll the site — they fail while it remains stopped, which is expected and does not roll back the deployment. If `Deploy to App Service` fails, keep the Web App stopped, set `DEPLOYMENT_HOLD=true`, and investigate the deployment failure. Once the cause is resolved, clear the hold only to retry deployment of the recorded cutover commit, keeping the Web App stopped throughout. Do not restart the old application to make deployment succeed.
7. **Start the app and verify the build.** Start the Web App only after `Deploy to App Service` has succeeded for the recorded cutover commit. A failed or cancelled deployment must leave the app stopped.

   ```powershell
   az webapp start --name <web-app-name> --resource-group rg-tradingengine-dev
   ```

   Then verify the anonymous endpoints directly — the workflow's own checks may already have reported failure while the app was still stopped:

   ```powershell
   Invoke-RestMethod "https://<web-app-hostname>/health"                  # {"status":"Healthy"}
   (Invoke-RestMethod "https://<web-app-hostname>/version").commit       # equals the step-2 SHA
   ```

8. **Smoke-test a real registration.** The administration endpoints sit behind Easy Auth: send a bearer token **for this API** acquired by an approved client application (see [Easy Auth](easy-auth-entra-id.md) — an ordinary Azure CLI token does not have the right audience and is rejected), or perform the requests from a browser signed in through `/.auth/login/aad` as an allowlisted owner. With a bearer token and a symbol unique to this run:

   ```powershell
   $headers = @{ Authorization = "Bearer <api-access-token>" }
   $symbol = "CUT-" + [guid]::NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant()
   $body = @{
       symbol = $symbol
       exchange = "XTEST"
       quoteCurrency = "USD"
       samplingIntervalSeconds = 60
       monitoringState = "configured"
       priceScale = 4
       supportZones = @(
           @{
               id = "support-a"; lower = 95.0; level = 100.0; upper = 105.0
               conditions = @(
                   @{ type = "buy-zone"; actionId = "publish-signal" },
                   @{ type = "support-loss"; actionId = "publish-signal" }
               )
           }
       )
       resistanceZones = @(
           @{
               id = "resistance-a"; lower = 120.0; level = 125.0; upper = 130.0
               conditions = @(
                   @{ type = "breakout"; actionId = "publish-signal" }
               )
           }
       )
   } | ConvertTo-Json -Depth 10

   $post = Invoke-WebRequest -Method Post `
       -Uri "https://<web-app-hostname>/api/watched-instruments" `
       -Headers $headers -ContentType 'application/json' -Body $body
   if ($post.StatusCode -ne 201) { throw "POST returned $($post.StatusCode)" }
   $registered = $post.Content | ConvertFrom-Json

   $get = Invoke-WebRequest `
       -Uri "https://<web-app-hostname>/api/watched-instruments/$($registered.id)" `
       -Headers $headers
   if ($get.StatusCode -ne 200) { throw "GET returned $($get.StatusCode)" }
   $read = $get.Content | ConvertFrom-Json
   ```

   The zone conditions must appear in the order shown: a support zone requires `buy-zone` then `support-loss`, a resistance zone requires `breakout`; both zone arrays may be empty for a price-only instrument. The POST returns **201** with a `Location` header and the new `id` in the body. `GET /api/watched-instruments/{id}` returns **200** with that registration's instrument and definition — it reads the configuration applicable at the instant the request executes and takes no lookup instant, so a point before the revision's `EffectiveFrom` cannot be requested through it. Confirm the response `symbol` matches and, for example, `supportZones[0].level` is 100.
9. **Verify persistence.** In Query Editor confirm the write landed in the new model only:

   ```sql
   SELECT m.Id AS RuleId, m.CreatedAt, r.RevisionNumber, r.EffectiveFrom, r.EffectiveTo
   FROM MonitoringRules m
   JOIN MonitoringRuleRevisions r ON r.MonitoringRuleId = m.Id
   WHERE m.WatchedInstrumentId = '<registered-id>';
   -- one row: RevisionNumber 1, EffectiveFrom = the registration instant, EffectiveTo NULL

   SELECT 1 FROM ChartAnalysisDefinitions WHERE WatchedInstrumentId = '<registered-id>';
   -- expect no rows: the new model does not write the legacy table
   ```

   **Leave the synthetic instrument in place.** There is no delete endpoint, and the restrictive foreign keys deliberately prevent removing a rule while its revisions exist. The `CUT-` symbol marks the record as synthetic.
10. **Resume.** Remove the temporary firewall rule (section 7), confirm `DEPLOYMENT_HOLD` stays cleared and lift the `main` freeze.

**Recovery.** Fix forward once the migration has applied — it ran once and will never run again, so nothing can rebuild the backfill automatically:

- The safe resting state after any failed step is Web App stopped plus `DEPLOYMENT_HOLD` set. A failed step must never end by restarting an incompatible writer: do not start the old build, and do not clear the hold, as part of reacting to a failure.
- Redeploying the previous application build is a **diagnosis step only** and only while writes stay quiesced. If the old build is allowed to serve registrations, they land only in the legacy table; rerunning `Migrate development database` will not synchronise the models, because EF never re-executes an applied migration.
- If legacy writes occurred after the backfill, stop the cutover there: keep the old build stopped, keep the new build undeployed, and reconcile under a separately reviewed procedure (for example, a reviewed script that replays the affected legacy rows into `MonitoringRules`/`MonitoringRuleRevisions`) before the new application resumes.
- Never run the migration's `Down`, delete rows from `__EFMigrationsHistory`, or delete revision history to force a re-backfill — each of those destroys committed configuration rather than recovering it.


## Active listing uniqueness rollout (#159)

Migration `20261128182308_UniqueActiveInstrumentListing` replaces the active
exchange/symbol/currency index with a filtered unique exchange/symbol index.
Configured and Monitored instruments both reserve their listing; logical deletion
releases that identity while preserving history. Registration checks local identity
before provider access and returns HTTP 409 with `existingInstrumentId` when known.
The database remains the authority for racing submissions.

Before rollout, run this read-only diagnostic in the intended private database:

```sql
SELECT UPPER(LTRIM(RTRIM(Exchange))) AS Exchange,
       UPPER(LTRIM(RTRIM(Symbol))) AS Symbol,
       COUNT(*) AS ActiveCount
FROM WatchedInstruments
WHERE DeletedAt IS NULL
GROUP BY UPPER(LTRIM(RTRIM(Exchange))), UPPER(LTRIM(RTRIM(Symbol)))
HAVING COUNT(*) > 1;
```

Keep its results private. If it returns any groups, stop and prepare a separately
approved remediation and recovery plan. Do not automatically delete/merge records
or reassign prices, signals or revision history. The migration repeats this check
under a table lock in its transaction and throws before changing the index if a
conflict exists. Index creation also protects against concurrent writers; allow a
maintenance window for locking and normal index-build costs.

Hold automatic deployment using the established deployment-hold procedure, apply
the migration, then deploy the matching API and client. Do not enable the new flow
against the old constraint. Verify the deployed version and the authenticated
walkthrough in `etoro-market-data-adapter.md`, including a direct duplicate API
request, before closing #159. No new application setting or provider permission is
required. A rollback to the previous application can retain the stronger index;
the older application may report a generic identifier conflict for the new index,
but the database still rejects duplicates. If a
schema downgrade is deliberately required, the Down migration restores the prior
filtered index without modifying rows, but weakens duplicate protection. Stop
registration writes during a coordinated rollback and verify history afterwards.
