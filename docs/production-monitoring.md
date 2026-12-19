# Production monitoring setup and release runbook

Refs #104. This change prepares a separate production monitor with **no order execution**. Merging does not provision resources or copy data. The rollout creates production with workers disabled and no database, copies development into that absent database, verifies the baseline and permissions, then proves production collection before considering any development SQL cost change. Production uses a separate resource group, Linux B1 plan, Web App, Basic SQL database/server, runtime identity, Easy Auth identity and telemetry workspace. The portal displays an explicit environment label independently of `ASPNETCORE_ENVIRONMENT`.

## Cost and cutover decision

Planning estimate checked 4 December 2026 using the [Azure Retail Prices API](https://learn.microsoft.com/rest/api/cost-management/retail-prices/azure-retail-prices), currency GBP, region `ukwest`, Consumption rates:

| Production component | Unit rate | Monthly estimate |
| --- | --- | --- |
| App Service Basic Plan — Linux B1 | £0.0137/hour | £10.00 at 730 hours |
| SQL Database Single Basic, SKU B (5 DTUs, 2 GiB) | £0.1533/day | £4.66 at 730/24 days |
| App Insights / Log Analytics, failure-alert rules, ACS email, bandwidth | Usage dependent | Additional; confirm usage and included allowances |
| Fixed compute/database subtotal | | **£14.66/month** |

These are planning retail rates, not an account quote or spending cap; tax and agreement-specific prices may differ. Confirm the [App Service](https://azure.microsoft.com/en-gb/pricing/details/app-service/linux/) and [SQL](https://azure.microsoft.com/en-gb/pricing/details/azure-sql-database/single/) calculator totals in the actual subscription before approving. The 0.1 GB/day telemetry ingestion cap is not a financial hard cap. Add a resource-group cost budget and alerts before cutover.

| Development option | Tradeoff / decision |
| --- | --- |
| Keep the existing development environment initially | Least disruption; production adds the amount above to the existing bill. Dev can keep collecting within an agreed provider budget; disable its real email delivery before production becomes the sender. |
| New free-offer serverless dev database, existing B1 app | Potentially removes dev SQL compute charges within the free allowance. Consider only after production is proven. The offer requires a new database; an existing database cannot be converted or restored into it. Review a separate data-transfer/test-data plan, eligibility and collection availability. |
| Local development plus optional low-cost test hosting | Lowest potential idle cloud cost, but requires a deliberate dev-hosting redesign and separate verification. Stopping a B1 app does **not** stop its plan charge. |

The [SQL free-offer documentation](https://learn.microsoft.com/azure/azure-sql/database/free-offer) describes the allowance and eligibility. Eligibility in the target subscription has **not** been verified by this code change. The free offer may pause when its allowance is exhausted, so it is not the default for uninterrupted production collection.

The agreed sequence is **copy → compare → prove production → review dev costs**. Azure creates a [transactionally consistent database copy](https://learn.microsoft.com/azure/azure-sql/database/database-copy), preserving history, identifiers and configuration. Once completed, these are independent databases, not continuously synchronised replicas. Freeze writes for the copy and baseline comparison; later collection will naturally differ in timings and prices. Compare coverage, freshness and failures after resuming, rather than expecting permanent row equality.

Before provisioning, record privately: approved monthly budget, region/tier, maintenance window, source recovery point and recovery owner, provider quota allocation and intended recipients. Keep the existing dev SQL tier throughout this rollout. Set `PRODUCTION_COST_APPROVED=true` only after the actual cost decision. Agreeing the rollout sequence alone is not a spending approval. These flags record operator decisions; GitHub/Azure access controls enforce who can make them.

## One-time setup order

1. Create GitHub environments and production OIDC identities below. Review dev identities too: no dev principal may have Contributor/Owner on production or the entire subscription. Existing dev infrastructure may retain its limited subscription deployment/resource-group-creation role plus Contributor **only on the dev group**. Dev app/migration identities remain scoped to dev. Validate denied production access with those identities before cutover.
2. After cost approval, create `rg-tradingengine-prod` in the chosen region and give it tag `environment=prod`. The production template is resource-group scoped; it cannot create another resource group. Grant the production infrastructure principal Contributor on this group only. Creating the empty group does not provision the paid app or database.
3. Create a separate single-tenant production Easy Auth app registration and set the initial infrastructure secrets below. No client secret is needed. Deploy with collection, recommendations, notifications and weekly reports disabled.
4. Run **Production infrastructure** on `main` with `apply=false`. Inspect the template and the aggregate change summary. Real resource IDs/settings are deliberately omitted from public Actions summaries; use a private Azure view if a detailed preview is needed. Run again with `apply=true` after reviewing the plan and setting the cost flag.
5. Finish Easy Auth federation. Read generated names from Azure and configure the copy, release and migration environments. The production logical SQL server exists, but its application database deliberately does not.
6. Merge and deploy the release to development; require a successful **Deploy development** run. Inspect its `api-package` artifact, including `migrations.sql`. Production accepts only a successful main push/manual run, with successful build/test and deployment jobs and an unexpired package from that exact SHA.
7. Complete the stopped-app copy, baseline comparison, delivery reconciliation and contained-user isolation below. Only then set `PRODUCTION_DATABASE_VERIFIED=true` on all three ongoing production environments. Re-run the infrastructure preview/apply with workers still disabled so Bicep manages the verified database.
8. Run **Release production**, choose that development run ID and `operation=migrate`. Approve the production-database-migration gate. Start the production app with workers disabled, then run `operation=deploy` and approve the production gate. The packaged migrations apply only changes missing from the copied history.
9. Complete authenticated acceptance and cutover below. No production workflow runs automatically on push, pull request or development deployment. Do not change dev SQL until final acceptance and a separate dev cost decision.

## GitHub environments and identities

Repository → **Settings → Environments → New environment**:

| Environment | Purpose | Azure identity / permissions |
| --- | --- | --- |
| `production-infrastructure` | Preview/apply the fixed production Bicep template | Dedicated Entra application/service principal; Contributor only on `rg-tradingengine-prod`; no role-assignment rights |
| `production-database-migration` | Apply the release's EF bundle | Dedicated Entra application/service principal; SQL firewall/read role scoped to production group, plus contained database roles below |
| `production` | Promote a tested app package | Dedicated Entra application/service principal; Website Contributor only on the production Web App |
| `production-data-bootstrap` | One-time development-to-production database copy | Temporary dedicated Entra principal with copy permissions on the two SQL servers and Reader on the two apps; revoke after verification |

For each environment, restrict deployment branches to **main**, configure required reviewers and disable administrator bypass where supported. Never reuse a dev deployment identity for production. Avoid repository-level fallback values for these environment-specific names; define every required value explicitly on its environment. If required reviewers cannot be enforced under the repository's plan, do not claim an enforced approval gate; resolve that before production activation.

Create four deployment app registrations/service principals in Entra, including the temporary copy identity. On each registration: **Certificates & secrets → Federated credentials → Add credential**. Use issuer `https://token.actions.githubusercontent.com`, audience `api://AzureADTokenExchange`, and the repository's configured subject format. For ID-qualified subjects, as described in [infrastructure OIDC setup](github-actions-infrastructure-deployment.md), substitute the owner and repository numeric IDs:

```text
repo:<owner>@<owner-id>/<repository>@<repository-id>:environment:production-infrastructure
repo:<owner>@<owner-id>/<repository>@<repository-id>:environment:production-database-migration
repo:<owner>@<owner-id>/<repository>@<repository-id>:environment:production
repo:<owner>@<owner-id>/<repository>@<repository-id>:environment:production-data-bootstrap
```

Choose the subject matching that identity's single environment; verify the actual configured repository OIDC format rather than using the portal's unqualified default blindly. Do not create client passwords or grant a production credential to development workflows.

The migration ARM custom role needs only `Microsoft.Sql/servers/read`, `Microsoft.Sql/servers/databases/read`, `Microsoft.Sql/servers/firewallRules/read`, `Microsoft.Sql/servers/firewallRules/write`, `Microsoft.Sql/servers/firewallRules/delete`, and `Microsoft.Resources/subscriptions/resourceGroups/read`. Assign it on the production group, following the mechanics in the [SQL runbook](azure-sql-operations-runbook.md), substituting production names. Each migration adds a runner-specific rule and removes it in an `always()` step; verify removal after a cancelled runner. No SQL password is stored.

For the temporary copy principal, follow the [database-copy ARM permission requirements](https://learn.microsoft.com/azure/azure-sql/database/database-copy#permissions): source-server custom role with `Microsoft.Sql/servers/databases/read` and `Microsoft.Sql/servers/databases/write`; destination-server custom role with those actions plus `Microsoft.Sql/servers/read`. Assign Reader on the two Web Apps for stopped-state checks. Scope grants to those resources, not either subscription. The temporary identity intentionally bridges the environments during bootstrap; it must not become a runtime or normal deployment identity. Remove its role assignments and federated credential after verification, and inspect copied database ownership. The workflow does not grant or revoke permissions automatically.

## Exact GitHub secret instructions

Open the environment from the table above → **Environment secrets → Add environment secret**. Enter the name exactly, paste its value directly into GitHub and save. Do not paste values into chat, shell command history, issues, PRs or workflow logs. GitHub stores the encrypted destination secret; it cannot reveal its value later. Azure identifiers are kept here too to avoid exposing private deployment metadata in public repository variables.

| Secret | Environments | Source / value |
| --- | --- | --- |
| `AZURE_SUBSCRIPTION_ID` | All four | Azure subscription → Overview → Subscription ID; this workflow copies within one subscription |
| `AZURE_TENANT_ID` | All four | Entra → Overview → Tenant ID |
| `AZURE_INFRA_CLIENT_ID` | production-infrastructure | Application (client) ID of the new production **infrastructure** registration |
| `AZURE_MIGRATION_CLIENT_ID` | production-database-migration | Application (client) ID of the new production **migration** registration |
| `AZURE_CLIENT_ID` | production | Application (client) ID of the new production **application deployment** registration |
| `AZURE_COPY_CLIENT_ID` | production-data-bootstrap | Application (client) ID of the temporary **database copy** registration |
| `AZURE_SQL_ENTRA_ADMIN_LOGIN` | production-infrastructure | Display name of the selected SQL Entra administrator user/group |
| `AZURE_SQL_ENTRA_ADMIN_OBJECT_ID` | production-infrastructure | That administrator's Entra **object ID**, not an app/client ID |
| `AZURE_SQL_ENTRA_ADMIN_PRINCIPAL_TYPE` | production-infrastructure | `User`, `Group` or `Application`, matching the selected administrator |
| `AZURE_ENTRA_AUTH_CLIENT_ID` | production-infrastructure | Application (client) ID of the separate production **portal sign-in** registration |
| `AZURE_ENTRA_AUTH_ALLOWED_PRINCIPALS` | production-infrastructure | JSON array of allowed users' Entra object IDs, e.g. `["<owner-object-id>"]` |
| `AZURE_DATABASE_PROBE_KEY` | production-infrastructure and production | The same newly generated random production-only value in both places; at least 32 characters. Generate with a password manager. Do not reuse dev's key. |
| `ETORO_MARKET_DATA_API_KEY` | production-infrastructure | Production-approved eToro public API key; source is eToro, or its existing Azure app setting if deliberately reusing a quota/account |
| `ETORO_MARKET_DATA_USER_KEY` | production-infrastructure | Corresponding private/user key; keep the pair together and account for shared quotas |
| `ETORO_MARKET_DATA_EXCHANGE_MAP` | production-infrastructure | Private JSON object of application exchange codes to provider-name arrays; approve/reuse the intended mapping |
| `ETORO_MARKET_DATA_QUOTE_CURRENCY_MAP` | production-infrastructure, optional | Private legacy native-unit map JSON; empty means `{}`. Listing confirmations remain in their own environment's database. |
| `PRICE_COLLECTION_EXCHANGE_SESSIONS` | production-infrastructure | Approved private session JSON. Do not copy only one flattened Azure setting; preserve the complete structure. |
| `ASSET_EMAIL_COOLDOWN` | production-infrastructure | Approved private cooldown policy JSON; required when notifications are enabled |
| `ACS_EMAIL_CONNECTION_STRING` | production-infrastructure | Azure Communication Services resource → Keys → Connection string, for the approved production sender resource |
| `ACS_EMAIL_SENDER_ADDRESS` | production-infrastructure | Connected Email Communication Services domain → MailFrom sender address |
| `ACS_EMAIL_RECIPIENT_ADDRESSES` | production-infrastructure | Deliberately selected recipients, comma-separated |
| `WEEKLY_REPORT_SETTINGS` | production-infrastructure, optional | Private JSON per [weekly reports](weekly-signal-reports.md); production-specific deployment identity and production origin, not a copied dev identity. Omit or keep disabled during bootstrap. |

Market-data and email secrets can be added after the initial disabled deployment, but must be in place before enabling the corresponding services. Copy only values intended to be shared. Probe keys, deployment identities, portal registrations and production targets must be independent. Existing Azure app settings can be a source for operational values; Azure is not the source of every credential, and GitHub cannot reveal existing secret values.

### Environment variables (not secrets)

In the same environment page choose **Environment variables → Add environment variable**:

| Environment | Variable | Value |
| --- | --- | --- |
| production-infrastructure | `PRODUCTION_COST_APPROVED` | Initially `false`; `true` only after the cost/cutover plan is approved |
| production-data-bootstrap | `PRODUCTION_COST_APPROVED` | Same explicit cost decision as infrastructure |
| production-infrastructure, production-database-migration, production | `PRODUCTION_DATABASE_VERIFIED` | Initially `false`; `true` only after copied baseline, delivery state and permissions pass verification |
| production-infrastructure | `PRODUCTION_CUTOVER_APPROVED` | Initially `false`; enables the collection/report cutover only after quota and history decisions |
| production-infrastructure | `ENABLE_PRICE_COLLECTION` | Initially `false` |
| production-infrastructure | `ENABLE_RECOMMENDATIONS` | Initially `false` |
| production-infrastructure | `ENABLE_NOTIFICATIONS` | Initially `false` |
| production-infrastructure | `ENABLE_PIPELINE_FAILURE_ALERTS` | Initially `false`; approve the alert-rule costs before enabling |
| production-database-migration | `AZURE_SQL_SERVER_NAME` | Generated production SQL server name from Azure |
| production | `AZURE_WEBAPP_NAME` | Generated production Web App name from Azure |
| production-infrastructure | `AZURE_SQL_SERVER_NAME` | Same production server name; required when `PRODUCTION_DATABASE_VERIFIED=true` |
| production-data-bootstrap | `SOURCE_WEBAPP_NAME`, `SOURCE_SQL_SERVER_NAME` | Existing development resource names from Azure |
| production-data-bootstrap | `DESTINATION_WEBAPP_NAME`, `DESTINATION_SQL_SERVER_NAME` | Generated production resource names from Azure |

The resource group and database names are pinned in the workflows. The app hostname and SQL FQDN are derived from Azure after checking subscription, names and `environment=prod` tags. They are not operator-supplied URLs. A development name is rejected. Production operations share one concurrency lock so infrastructure, migrations and app deployment cannot race.

## Copy and compare the baseline

1. Arrange a bounded collection maintenance window. Record a restorable source recovery point and current release/configuration privately. Pause configuration changes, migrations, scheduled maintenance and manual SQL writers. Stop dev recommendation generation first, reconcile queued/in-flight notification and weekly-report delivery through supported workflows, then disable delivery durably. A provider-accepted send without a recorded result needs reconciliation, not a blind resend. Keep cooldown and delivery audit history intact.
2. Stop **both** Web Apps in Azure. Confirm stopped state and absence of application writes. Stopping apps does not block an independent SQL client; the operator must enforce that part of the write freeze. Set `DEPLOYMENT_HOLD=true` at repository level, with no conflicting environment override. This blocks new dev app, infrastructure and migration deployments. Confirm the bootstrap environment also resolves the hold to true, verify no dev job remains in flight, and avoid manual restarts/writes during the window. A hold does not cancel work already running. Clear the hold only after baseline comparison and isolation are complete.
3. Run **Copy development database to production** from `main` with the maintenance attestation checked. It verifies subscription, stopped apps, names/tags, online Basic source and absent destination and the development deployment hold before invoking Azure SQL copy. It never overwrites an existing database. It waits for Online and applies production tags. A timeout can leave a copy in progress: inspect it privately rather than repeatedly retrying or deleting it.
4. With both apps still stopped and no writers, run [the baseline SQL](../infra/verify-database-copy.sql) against each database using an approved SQL client. Keep results private. Compare schema, migration history, exact counts for every user table, per-instrument observation coverage and delivery summaries. Inspect configuration/revision, signal, cooldown and pending-work records as listed below. Every unexplained difference blocks acceptance. Counts and summaries do not prove every cell is identical; use a private full data comparison if copy provenance or write quiescence is uncertain.
5. Review copied database users, roles, direct grants and ownership. Remove dev service principals and runtime access from production, add production users below, and verify dev identities cannot connect/write to production. Keep source permissions unchanged. Inspect exact principals before changes; do not run a blanket user-drop script or remove administrator/recovery access.
6. Record verification evidence privately, including the copy operation, frozen baseline and expected permission differences. Revoke temporary copy access. Set `PRODUCTION_DATABASE_VERIFIED=true` on the three ongoing production environments. The copy workflow does not set the flag or claim data/permission verification automatically.
7. Resume dev with real notifications and weekly email disabled. Dev can collect within the agreed provider budget. Keep production workers disabled until release and acceptance below. Dev is independently writable; never synchronise dev experiments back into production.

The private comparison must include watched-instrument identities/settings, listing confirmations, chart definitions/rule revisions, observations/attempts, recommendation checkpoints, notification intents/matches/attempts, cooldown state, signal tracking/audit, and weekly reports/items/attempts/schedules. Preserve identifiers and audit links. Pending work needs a documented disposition before enabling production delivery. Do not delete history or mark messages sent merely to clear the queue. Keep unresolved delivery disabled until reconciled. Production weekly reports need their own deployment identity and origin; inspect copied schedules and queued reports so a new identity cannot cause an unintended historical report.

## Finish portal authentication and SQL access

After initial infrastructure creation:

- On the production sign-in registration, set Web redirect URI `https://<production-host>/.auth/login/aad/callback`, enable **ID tokens**, and set Application ID URI `api://<production-auth-client-id>`.
- Add a **Managed Identity** federated credential for `id-tradingengine-easyauth-prod` on this registration. This identity is distinct from the app's SQL runtime identity and GitHub identities. Follow [Easy Auth setup](easy-auth-entra-id.md) with production names; do not disable authentication to troubleshoot bootstrap.
- After the copy is online, connect as its configured Entra administrator using the Azure portal Query editor or an approved SQL client, then inspect/remove copied dev access. Temporarily allow the operator IP if needed, then remove it.
- Create a contained user for the production app's **system-assigned identity**, grant only `db_datareader` and `db_datawriter`.
- Create a contained user for the production migration service principal, grant `db_ddladmin`, `db_datareader` and `db_datawriter`. Neither runtime nor migration needs `db_owner`.

```sql
CREATE USER [<production-app-name>] FROM EXTERNAL PROVIDER;
ALTER ROLE db_datareader ADD MEMBER [<production-app-name>];
ALTER ROLE db_datawriter ADD MEMBER [<production-app-name>];
CREATE USER [<production-migration-principal-name>] FROM EXTERNAL PROVIDER;
ALTER ROLE db_ddladmin ADD MEMBER [<production-migration-principal-name>];
ALTER ROLE db_datareader ADD MEMBER [<production-migration-principal-name>];
ALTER ROLE db_datawriter ADD MEMBER [<production-migration-principal-name>];
```

Use the unambiguous identity/object-ID procedure in the SQL runbook if display names collide. These are one-time data-plane grants, not schema migrations. They require the SQL administrator; Azure Contributor alone is insufficient.

## Release, rollback and retained artifacts

The development build publishes one `api-package` artifact containing `api.zip`, a self-contained Linux migration bundle, `migrations.sql` and `release.json` (commit and SHA-256 file digests). Retention is 30 days. Keep a verified rollback artifact available before each promotion; an expired artifact is rejected. Preserve long-term releases in a separately approved private artifact store if 30 days is insufficient. Do not reconstruct an expired package and label it the old tested build.

The EF CLI version is aligned to the centrally managed EF packages. The same bundle is downloaded for production; production does not rebuild application code or resolve new NuGet versions. `migrate` applies forward migrations only; inspect the idempotent SQL and schema compatibility first. `deploy` never migrates. Apply any required compatible migrations **before** app promotion, with a restorable backup/PITR plan. If a migration is incompatible with the running app, schedule an explicit maintenance/cutover instead of relying on this normal additive path.

Before uploading an app package, the Production workflow reads `TradingEngine.Api.runtimeconfig.json` from the verified `api.zip` and checks the target App Service’s `linuxFxVersion`. The .NET major and minor versions must match. App Service manages patch updates. A mismatch or unreadable configuration blocks the upload, including during rollback. Select a compatible package or update the Production runtime through the separate infrastructure workflow first. This check does not run for `migrate`.

`az webapp deploy --async false --track-status true` waits for the platform startup operation. The exact version assertion remains mandatory afterwards, together with the production label, health and protected database probe. A timeout or failed probe is a failed release; an accepted upload alone is not success. No probe key or response body is logged. A production deployment must not be considered fully accepted until the private walkthrough and two-slot checks below pass.

For an application rollback, select the previous retained **successful development run** and run `operation=deploy` again. Verify compatibility with the current schema before approving. Do not run down-migrations automatically or use restore to silently discard newer observations. If schema/data recovery is required, stop producers and approve a separate backup/restore/reconciliation plan. Pausing collection does not alter historical records.

## Activation and acceptance checklist

Keep evidence private or publish only anonymised aggregate outcomes. Story #104 remains open until these steps succeed:

- [ ] Confirm cost approval, recovery point, isolated credentials/RBAC and maintenance window. Verify dev deployment, migration, infrastructure and cleanup identities cannot modify production.
- [ ] Copy into an absent production database while writes are frozen; verify the baseline and resolve every unexplained difference. Review permissions/ownership, revoke temporary copy access and reconcile pending delivery. Preserve history and identifiers.
- [ ] Run production migration then app promotion from the same verified development run. Confirm exact commit, Production label, health and protected database connectivity.
- [ ] Verify anonymous API rejection, allowed-owner sign-in and non-owner rejection. Check the environment badge in both environments and copied instruments, listing confirmations and current definitions in the production UI.
- [ ] Allocate provider capacity across both collectors, reducing dev's test watchlist/frequency if needed. Disable dev real notification/weekly-report delivery durably before production delivery. Independent processes do not share a limiter or automatically receive separate quotas.
- [ ] Set `PRODUCTION_CUTOVER_APPROVED=true` and `ENABLE_PRICE_COLLECTION=true`, then apply production infrastructure. Observe at least two successive due observations for eligible instruments, with persistence audits and advancing timestamps. A closed-market skip does not count as a successful observation.
- [ ] Continue the production proving period through relevant exchange sessions and continuously open markets. Check eligible-instrument coverage, latest observation ages, gaps, checkpoints, request/batch counts, failures/deferrals and absence of duplicate recommendations. Compare equivalent coverage/freshness in dev; different collection times/prices are expected after the frozen baseline.
- [ ] Enable recommendations, then notifications after recipient/cooldown verification and an isolated synthetic delivery test. Resolve copied pending work first. Enable weekly reports deliberately with the production deployment identity and verified schedule.
- [ ] Exercise rollback with a schema-compatible retained release; repeat version/health/database checks. Check temporary firewall cleanup, actual spend and SQL size.
- [ ] Only after production is proven, review dev SQL savings separately. Keep its current database until any replacement has been populated, compared and shown to collect within the selected tier's limits. A free-offer replacement may pause at its allowance; it is not a promise of uninterrupted collection or an in-place Basic downgrade.

If cutover fails, disable production collection/delivery and verify workers stopped. Restore dev's previous service only after reconciling any production-only observations or delivered alerts and checking provider capacity. Once both databases have written independently, switching back is not a lossless database rollback; do not merge or overwrite histories automatically.
