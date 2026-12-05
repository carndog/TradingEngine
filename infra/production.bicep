targetScope = 'resourceGroup'

@description('Private production settings supplied by the protected environment; never stored in source control.')
@secure()
param settings object

@description('Reconcile the database only after the development copy has been created and verified. Bootstrap leaves the destination database absent for the copy operation.')
param manageDatabase bool = false

@description('Enable collection only after the separate cutover approval and provider quota checks.')
param enablePriceCollection bool = false

@description('Enable read-only evaluation after production monitoring has been verified.')
param enableRecommendations bool = false

@description('Enable delivery after recipient and cooldown verification.')
param enableNotifications bool = false

@description('Enable repeated pipeline-failure alerts.')
param enablePipelineFailureAlerts bool = false

var suffix = uniqueString(subscription().subscriptionId, resourceGroup().id)
var appName = 'app-tradingengine-prod-${suffix}'
var serverName = 'sql-tradingengine-prod-${suffix}'
var databaseName = 'sqldb-tradingengine-prod'
var tags = { project: 'trading-engine', environment: 'prod' }

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring-prod'
  params: {
    logAnalyticsWorkspaceName: 'log-tradingengine-prod'
    applicationInsightsName: 'appi-tradingengine-prod'
    location: resourceGroup().location
    retentionInDays: 30
    dailyDataCapGb: '0.1'
    enablePipelineFailureAlerts: enablePipelineFailureAlerts
    tags: tags
  }
}

module sqlServer 'modules/sql-server.bicep' = {
  name: 'sqlServer-prod'
  params: {
    sqlServerName: serverName
    location: resourceGroup().location
    entraAdminLogin: settings.sqlEntraAdminLogin
    entraAdminObjectId: settings.sqlEntraAdminObjectId
    entraAdminPrincipalType: settings.sqlEntraAdminPrincipalType
    tags: tags
  }
}

module sqlDatabase 'modules/sql-database.bicep' = if (manageDatabase) {
  name: 'sqlDatabase-prod'
  params: {
    sqlServerName: serverName
    databaseName: databaseName
    location: resourceGroup().location
    useBasic: true
    tags: tags
  }
  dependsOn: [sqlServer]
}

module appService 'modules/app-service.bicep' = {
  name: 'appService-prod'
  params: {
    appServicePlanName: 'asp-tradingengine-prod'
    webAppName: appName
    location: resourceGroup().location
    appServiceSkuName: 'B1'
    deploymentEnvironment: 'prod'
    tradingEngineConnectionString: 'Server=tcp:${serverName}${environment().suffixes.sqlServerHostname},1433;Database=${databaseName};Authentication=Active Directory Default;Encrypt=True;'
    databaseProbeKey: settings.databaseProbeKey
    configureEntraAuth: true
    entraAuthClientId: settings.entraAuthClientId
    entraAuthAllowedPrincipalIds: settings.entraAuthAllowedPrincipalIds
    easyAuthIdentityName: 'id-tradingengine-easyauth-prod'
    applicationInsightsConnectionString: monitoring.outputs.applicationInsightsConnectionString
    priceCollectionEnabled: enablePriceCollection
    etoroMarketDataApiKey: settings.etoroMarketDataApiKey
    etoroMarketDataUserKey: settings.etoroMarketDataUserKey
    marketDataExchangeMap: settings.marketDataExchangeMap
    marketDataQuoteCurrencyMap: settings.marketDataQuoteCurrencyMap
    priceCollectionExchangeSessions: settings.priceCollectionExchangeSessions
    recommendationsEnabled: enableRecommendations
    notificationsEnabled: enableNotifications
    assetEmailCooldown: settings.assetEmailCooldown
    acsEmailConnectionString: settings.acsEmailConnectionString
    acsEmailSenderAddress: settings.acsEmailSenderAddress
    acsEmailRecipientAddresses: settings.acsEmailRecipientAddresses
    weeklyReportSettings: settings.weeklyReportSettings
    tags: tags
  }
}
