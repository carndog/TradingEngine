targetScope = 'subscription'

@description('Short environment name, for example dev.')
param environmentName string

@description('Azure region for all resources.')
param location string

@description('Naming prefix applied to generated resource names.')
param namingPrefix string

@description('App Service Plan SKU name. B1 is the low-cost development default.')
param appServiceSkuName string = 'B1'

@description('Expiry of the subscription-assigned temporary App Service Plan free offer, preserved so deployments do not remove it.')
param appServicePlanFreeOfferExpirationTime string

@description('Common tags applied to all resources.')
param tags object

@description('Provision the Azure SQL logical server and database. Disabled by default; enabling is a deliberate issue-35 decision.')
param provisionAzureSql bool = false

@description('Select the always-on Basic database (5 DTUs, 2 GiB). Other environments default to the free serverless offer.')
param useBasicSqlDatabase bool = false

@description('Login/display name of the Microsoft Entra administrator for the SQL logical server. Required only when provisionAzureSql is true; never commit a live value.')
param sqlEntraAdminLogin string = ''

@description('Object ID of the Microsoft Entra administrator for the SQL logical server. Required only when provisionAzureSql is true; never commit a live value.')
param sqlEntraAdminObjectId string = ''

@description('Principal type of the Microsoft Entra administrator for the SQL logical server. Required only when provisionAzureSql is true.')
param sqlEntraAdminPrincipalType string = ''

@description('Shared key required in the X-Database-Probe-Key header for the /health/database endpoint. Required only when provisionAzureSql is true; never commit a live value.')
@secure()
param databaseProbeKey string = ''

@description('Enable App Service Easy Auth with Microsoft Entra ID on the Web App. When true, entraAuthClientId and entraAuthAllowedPrincipalIds are required at deploy time.')
param configureEntraAuth bool = false

@description('Application (client) ID of the single-tenant Entra app registration backing Easy Auth. Required when configureEntraAuth is true; never commit a live value.')
param entraAuthClientId string = ''

@description('Object IDs of the Entra principals allowed through Easy Auth (the owner allowlist). Required when configureEntraAuth is true; never commit live values.')
param entraAuthAllowedPrincipalIds array = []

@description('Retention in days for Application Insights and its Log Analytics workspace. 30 is the supported minimum and bounds development cost.')
@minValue(30)
@maxValue(730)
param applicationInsightsRetentionDays int = 30

@description('Daily ingestion cap in GB on the Log Analytics workspace, as a string to allow fractional values. A safeguard against ingestion spikes, not a cost bound: excess data above the cap is still billed and collection resumes at a workspace-specific reset hour.')
param logAnalyticsDailyDataCapGb string = '0.1'

@description('Keep collection, evaluation, notification delivery and weekly scheduling off even when their individual settings are supplied.')
param suspendBackgroundWorkers bool = false

@description('Enable the timer-triggered price collection hosted service inside the API. Disabled by default; enabling is a deliberate issue-9 decision and also requires exchange session app settings.')
param enablePriceCollection bool = false

@description('eToro market-data API key applied as the EToro__MarketData__ApiKey app setting. Supplied at deploy time from environment secrets; never commit a live value.')
@secure()
param etoroMarketDataApiKey string = ''

@description('eToro market-data user key applied as the EToro__MarketData__UserKey app setting. Supplied at deploy time from environment secrets; never commit a live value.')
@secure()
param etoroMarketDataUserKey string = ''

@description('Map of instrument exchange identifier to the provider exchange names accepted for it, flattened into indexed EToro__MarketData__ExchangeMap__* app settings. Supplied as a JSON object of string arrays at deploy time; an empty object emits no settings.')
@secure()
param marketDataExchangeMap object = {}

@description('Map of instrument exchange identifier and symbol to the provider native currency. Emitted two ways for a safe independent rollout of app and infrastructure: as the single EToro__MarketData__QuoteCurrencyMapJson app setting whose value is the JSON object (symbol keys containing periods stay verbatim inside the value, which Linux App Service cannot carry in setting names), and as legacy flattened EToro__MarketData__QuoteCurrencyMap__{exchange}__{symbol} settings for symbols without periods so a previous build keeps its discrete-key configuration until the JSON-reading build runs. Supplied as a JSON object of objects at deploy time; an empty object emits no settings.')
@secure()
param marketDataQuoteCurrencyMap object = {}

@description('Exchange session definitions keyed by exchange identifier, flattened into PriceCollection__ExchangeSessions__* app settings. Each value supports timeZone, alwaysOpen and windows[{days[], open, close}]. Supplied as a JSON object at deploy time; an empty object emits no settings.')
@secure()
param priceCollectionExchangeSessions object = {}

@description('Enable the saved-price recommendation evaluator hosted service inside the API. Disabled by default; enabling is a deliberate issue-11 decision.')
param enableRecommendations bool = false

@description('Enable the notification dispatch hosted service inside the API. Disabled by default; enabling is a deliberate issue-11 decision and requires the ACS email settings below.')
param enableNotifications bool = false

@description('Private asset email cooldown policy. An empty object disables the policy.')
@secure()
param assetEmailCooldown object = {}

@description('Azure Communication Services connection string applied as the Notifications__Email__ConnectionString app setting. Supplied at deploy time from environment secrets; never commit a live value.')
@secure()
param acsEmailConnectionString string = ''

@description('Sender address on the ACS email domain applied as the Notifications__Email__SenderAddress app setting, for example DoNotReply@<resource>.azurecomm.net.')
param acsEmailSenderAddress string = ''

@description('Comma-separated recipient addresses for recommendation emails, flattened into indexed Notifications__Email__RecipientAddresses__* app settings. Supplied at deploy time from environment secrets; never commit live values.')
@secure()
param acsEmailRecipientAddresses string = ''

@description('Private weekly-report configuration object. Empty keeps reporting disabled. Supply durable deployment/subscription identity, schedule, bounds, HTTPS application origin and recipientAddresses from environment secrets.')
@secure()
param weeklyReportSettings object = {}

@description('Enable scheduled-query alert rules for repeated price-collection and notification dispatch failures. Disabled by default as a deliberate enablement decision.')
param enablePipelineFailureAlerts bool = false

var resourceGroupName = 'rg-${namingPrefix}-${environmentName}'
var appServicePlanName = 'asp-${namingPrefix}-${environmentName}'
var webAppName = 'app-${namingPrefix}-${environmentName}-${uniqueString(subscription().subscriptionId, resourceGroupName)}'
var sqlServerName = 'sql-${namingPrefix}-${environmentName}-${uniqueString(subscription().subscriptionId, resourceGroupName)}'
var sqlDatabaseName = 'sqldb-${namingPrefix}-${environmentName}'
var sqlServerFullyQualifiedDomainName = '${sqlServerName}${environment().suffixes.sqlServerHostname}'
var easyAuthIdentityName = 'id-${namingPrefix}-easyauth-${environmentName}'
var applicationInsightsName = 'appi-${namingPrefix}-${environmentName}'
var logAnalyticsWorkspaceName = 'log-${namingPrefix}-${environmentName}'
var tradingEngineConnectionString = provisionAzureSql
  ? 'Server=tcp:${sqlServerFullyQualifiedDomainName},1433;Database=${sqlDatabaseName};Authentication=Active Directory Default;Encrypt=True;'
  : ''

module resourceGroup 'modules/resource-group.bicep' = {
  name: 'resourceGroup-${environmentName}'
  params: {
    resourceGroupName: resourceGroupName
    location: location
    tags: tags
  }
}

module appService 'modules/app-service.bicep' = {
  name: 'appService-${environmentName}'
  scope: az.resourceGroup(resourceGroupName)
  params: {
    appServicePlanName: appServicePlanName
    webAppName: webAppName
    location: location
    appServiceSkuName: appServiceSkuName
    appServicePlanFreeOfferExpirationTime: appServicePlanFreeOfferExpirationTime
    deploymentEnvironment: environmentName == 'dev' ? 'dev' : 'unknown'
    tradingEngineConnectionString: tradingEngineConnectionString
    databaseProbeKey: databaseProbeKey
    configureEntraAuth: configureEntraAuth
    entraAuthClientId: entraAuthClientId
    entraAuthAllowedPrincipalIds: entraAuthAllowedPrincipalIds
    easyAuthIdentityName: easyAuthIdentityName
    applicationInsightsConnectionString: monitoring.outputs.applicationInsightsConnectionString
    priceCollectionEnabled: !suspendBackgroundWorkers && enablePriceCollection
    etoroMarketDataApiKey: etoroMarketDataApiKey
    etoroMarketDataUserKey: etoroMarketDataUserKey
    marketDataExchangeMap: marketDataExchangeMap
    marketDataQuoteCurrencyMap: marketDataQuoteCurrencyMap
    priceCollectionExchangeSessions: priceCollectionExchangeSessions
    recommendationsEnabled: !suspendBackgroundWorkers && enableRecommendations
    notificationsEnabled: !suspendBackgroundWorkers && enableNotifications
    assetEmailCooldown: assetEmailCooldown
    acsEmailConnectionString: acsEmailConnectionString
    acsEmailSenderAddress: acsEmailSenderAddress
    acsEmailRecipientAddresses: acsEmailRecipientAddresses
    weeklyReportSettings: suspendBackgroundWorkers ? {} : weeklyReportSettings
    tags: tags
  }
  dependsOn: [
    resourceGroup
  ]
}

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring-${environmentName}'
  scope: az.resourceGroup(resourceGroupName)
  params: {
    logAnalyticsWorkspaceName: logAnalyticsWorkspaceName
    applicationInsightsName: applicationInsightsName
    location: location
    retentionInDays: applicationInsightsRetentionDays
    dailyDataCapGb: logAnalyticsDailyDataCapGb
    enablePipelineFailureAlerts: enablePipelineFailureAlerts
    tags: tags
  }
  dependsOn: [
    resourceGroup
  ]
}

module sqlServer 'modules/sql-server.bicep' = if (provisionAzureSql) {
  name: 'sqlServer-${environmentName}'
  scope: az.resourceGroup(resourceGroupName)
  params: {
    sqlServerName: sqlServerName
    location: location
    entraAdminLogin: sqlEntraAdminLogin
    entraAdminObjectId: sqlEntraAdminObjectId
    entraAdminPrincipalType: sqlEntraAdminPrincipalType
    tags: tags
  }
  dependsOn: [
    resourceGroup
  ]
}

module sqlDatabase 'modules/sql-database.bicep' = if (provisionAzureSql) {
  name: 'sqlDatabase-${environmentName}'
  scope: az.resourceGroup(resourceGroupName)
  params: {
    sqlServerName: sqlServerName
    databaseName: sqlDatabaseName
    location: location
    useBasic: useBasicSqlDatabase
    tags: tags
  }
  dependsOn: [
    sqlServer
  ]
}

output resourceGroupName string = resourceGroup.outputs.resourceGroupName
output webAppName string = appService.outputs.webAppName
output defaultHostName string = appService.outputs.defaultHostName
output managedIdentityPrincipalId string = appService.outputs.principalId
output easyAuthIdentityName string = appService.outputs.easyAuthIdentityName
output easyAuthIdentityPrincipalId string = appService.outputs.easyAuthIdentityPrincipalId
output applicationInsightsName string = monitoring.outputs.applicationInsightsName
output logAnalyticsWorkspaceName string = monitoring.outputs.logAnalyticsWorkspaceName
output sqlServerName string = sqlServer.?outputs.sqlServerName ?? ''
output sqlServerFullyQualifiedDomainName string = sqlServer.?outputs.fullyQualifiedDomainName ?? ''
output sqlDatabaseName string = sqlDatabase.?outputs.databaseName ?? ''
