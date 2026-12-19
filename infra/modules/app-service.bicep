@description('Name of the App Service Plan.')
param appServicePlanName string

@description('Globally unique name of the Web App.')
param webAppName string

@description('Azure region for the resources.')
param location string

@description('App Service Plan SKU name.')
param appServiceSkuName string

@description('Expiry of the subscription-assigned temporary App Service Plan free offer, preserved so deployments do not remove it.')
param appServicePlanFreeOfferExpirationTime string = ''

@description('Operator-facing deployment label, independent of the ASP.NET runtime environment.')
@allowed(['dev', 'prod', 'unknown'])
param deploymentEnvironment string = 'unknown'

@description('Passwordless Azure SQL connection string exposed as the ConnectionStrings__TradingEngine app setting. Empty means no database is configured.')
param tradingEngineConnectionString string = ''

@description('Shared key required in the X-Database-Probe-Key header for the /health/database endpoint, exposed as the Diagnostics__DatabaseProbeKey app setting. Empty disables the endpoint.')
@secure()
param databaseProbeKey string = ''

@description('Enable App Service Easy Auth with Microsoft Entra ID. When true, entraAuthClientId and entraAuthAllowedPrincipalIds are required.')
param configureEntraAuth bool = false

@description('Application (client) ID of the single-tenant Entra app registration backing Easy Auth.')
param entraAuthClientId string = ''

@description('Object IDs of the Entra principals allowed through Easy Auth (the owner allowlist). A successful tenant sign-in alone does not grant access.')
param entraAuthAllowedPrincipalIds array = []

@description('Name of the dedicated user-assigned managed identity used as the Easy Auth federated credential. Created only when configureEntraAuth is true; it must not be assigned to any other resource.')
param easyAuthIdentityName string = ''

@description('Application Insights connection string resolved from the monitoring resources during deployment, exposed as the APPLICATIONINSIGHTS_CONNECTION_STRING app setting. Empty disables Azure Monitor telemetry export.')
@secure()
param applicationInsightsConnectionString string = ''

@description('Enable the timer-triggered price collection hosted service, exposed as the PriceCollection__Enabled app setting.')
param priceCollectionEnabled bool = false

@description('eToro market-data API key, exposed as the EToro__MarketData__ApiKey app setting. Supplied at deploy time from environment secrets; empty omits the setting. Never commit a live value.')
@secure()
param etoroMarketDataApiKey string = ''

@description('eToro market-data user key, exposed as the EToro__MarketData__UserKey app setting. Supplied at deploy time from environment secrets; empty omits the setting. Never commit a live value.')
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

@description('Enable the saved-price recommendation evaluator hosted service, exposed as the Recommendations__Enabled app setting.')
param recommendationsEnabled bool = false

@description('Enable the notification dispatch hosted service, exposed as the Notifications__Enabled app setting.')
param notificationsEnabled bool = false

@description('Private operator settings for the asset email cooldown.')
@secure()
param assetEmailCooldown object = {}

@description('Azure Communication Services connection string, exposed as the Notifications__Email__ConnectionString app setting. Supplied at deploy time from environment secrets; empty omits the setting. Never commit a live value.')
@secure()
param acsEmailConnectionString string = ''

@description('Sender address on the ACS email domain, exposed as the Notifications__Email__SenderAddress app setting, for example DoNotReply@<resource>.azurecomm.net.')
param acsEmailSenderAddress string = ''

@description('Comma-separated recipient addresses for recommendation emails, flattened into indexed Notifications__Email__RecipientAddresses__* app settings. Supplied at deploy time from environment secrets; an empty value emits no settings. Never commit live values.')
@secure()
param acsEmailRecipientAddresses string = ''

@description('Private weekly-report configuration. Enabled defaults false; stable identity remains present when pausing. Recipients and application origin never belong in source control.')
@secure()
param weeklyReportSettings object = {}

@description('Tags applied to the resources.')
param tags object

var weeklyReportAppSettings = {
  WeeklyReports__Enabled: string(weeklyReportSettings.?enabled ?? false)
  WeeklyReports__DeploymentId: string(weeklyReportSettings.?deploymentId ?? '')
  WeeklyReports__SubscriptionId: string(weeklyReportSettings.?subscriptionId ?? 'operator')
  WeeklyReports__TimeZone: string(weeklyReportSettings.?timeZone ?? 'Europe/London')
  WeeklyReports__IsoDayOfWeek: string(weeklyReportSettings.?isoDayOfWeek ?? 7)
  WeeklyReports__LocalTime: string(weeklyReportSettings.?localTime ?? '18:00')
  WeeklyReports__BaseUrl: string(weeklyReportSettings.?baseUrl ?? '')
  WeeklyReports__PollIntervalSeconds: string(weeklyReportSettings.?pollIntervalSeconds ?? 30)
  WeeklyReports__GenerationLeaseSeconds: string(weeklyReportSettings.?generationLeaseSeconds ?? 600)
  WeeklyReports__ClaimLeaseSeconds: string(weeklyReportSettings.?claimLeaseSeconds ?? 120)
  WeeklyReports__MaxDispatchAttempts: string(weeklyReportSettings.?maxDispatchAttempts ?? 5)
  WeeklyReports__MaxReportsPerRun: string(weeklyReportSettings.?maxReportsPerRun ?? 10)
  WeeklyReports__MaxSnapshotRows: string(weeklyReportSettings.?maxSnapshotRows ?? 10000)
  WeeklyReports__MaxEmailRows: string(weeklyReportSettings.?maxEmailRows ?? 100)
  WeeklyReports__MaxEmailBytes: string(weeklyReportSettings.?maxEmailBytes ?? 128000)
}

var weeklyReportRecipients = weeklyReportSettings.?recipientAddresses ?? []
var weeklyReportRecipientSettings = reduce(
  range(0, length(weeklyReportRecipients)),
  {},
  (accumulated, index) => union(accumulated, {
    'WeeklyReports__RecipientAddresses__${index}': string(weeklyReportRecipients[index])
  }))

var emailRecipientList = filter(
  map(split(acsEmailRecipientAddresses, ','), entry => trim(entry)),
  entry => length(entry) > 0)

var emailRecipientSettings = reduce(
  range(0, length(emailRecipientList)),
  {},
  (accumulated, index) => union(
    accumulated,
    {
      'Notifications__Email__RecipientAddresses__${index}': emailRecipientList[index]
    }))

var exchangeMapSettings = reduce(
  items(marketDataExchangeMap),
  {},
  (accumulated, exchange) => union(
    accumulated,
    reduce(
      range(0, length(exchange.value)),
      {},
      (indexAccumulated, valueIndex) => union(
        indexAccumulated,
        {
          'EToro__MarketData__ExchangeMap__${exchange.key}__${valueIndex}': string(exchange.value[valueIndex])
        }))))

var quoteCurrencyMapJsonSetting = !empty(marketDataQuoteCurrencyMap)
  ? {
      EToro__MarketData__QuoteCurrencyMapJson: string(marketDataQuoteCurrencyMap)
    }
  : {}

var quoteCurrencyMapFlattenedSettings = reduce(
  items(marketDataQuoteCurrencyMap),
  {},
  (accumulated, exchange) => union(
    accumulated,
    reduce(
      items(exchange.value),
      {},
      (symbolAccumulated, symbol) => union(
        symbolAccumulated,
        contains(symbol.key, '.')
          ? {}
          : {
              'EToro__MarketData__QuoteCurrencyMap__${exchange.key}__${symbol.key}': string(symbol.value)
            }))))

var exchangeSessionSettings = reduce(
  items(priceCollectionExchangeSessions),
  {},
  (accumulated, exchange) => union(
    accumulated,
    {
      'PriceCollection__ExchangeSessions__${exchange.key}__TimeZone': exchange.value.?timeZone ?? ''
      'PriceCollection__ExchangeSessions__${exchange.key}__AlwaysOpen': string(exchange.value.?alwaysOpen ?? false)
    },
    reduce(
      range(0, length(exchange.value.?windows ?? [])),
      {},
      (windowAccumulated, windowIndex) => union(
        windowAccumulated,
        {
          'PriceCollection__ExchangeSessions__${exchange.key}__Windows__${windowIndex}__Open': exchange.value.windows[windowIndex].?open ?? ''
          'PriceCollection__ExchangeSessions__${exchange.key}__Windows__${windowIndex}__Close': exchange.value.windows[windowIndex].?close ?? ''
        },
        reduce(
          range(0, length(exchange.value.windows[windowIndex].?days ?? [])),
          {},
          (dayAccumulated, dayIndex) => union(
            dayAccumulated,
            {
              'PriceCollection__ExchangeSessions__${exchange.key}__Windows__${windowIndex}__Days__${dayIndex}': exchange.value.windows[windowIndex].days[dayIndex]
            }))))))

resource appServicePlan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: appServicePlanName
  location: location
  tags: tags
  kind: 'linux'
  sku: {
    name: appServiceSkuName
  }
  properties: {
    reserved: true
    ...(empty(appServicePlanFreeOfferExpirationTime) ? {} : {
      freeOfferExpirationTime: appServicePlanFreeOfferExpirationTime
    })
  }
}

resource easyAuthIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = if (configureEntraAuth) {
  name: easyAuthIdentityName
  location: location
  tags: tags
}

resource webApp 'Microsoft.Web/sites@2023-12-01' = {
  name: webAppName
  location: location
  tags: tags
  kind: 'app,linux'
  identity: configureEntraAuth
    ? {
        type: 'SystemAssigned, UserAssigned'
        userAssignedIdentities: {
          '${easyAuthIdentity.id}': {}
        }
      }
    : {
        type: 'SystemAssigned'
      }
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: deploymentEnvironment == 'dev' ? 'dotnet|11' : 'DOTNETCORE|10.0'
      appCommandLine: 'dotnet TradingEngine.Api.dll'
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      healthCheckPath: '/health'
      alwaysOn: true
    }
  }
}

resource webAppAppSettings 'Microsoft.Web/sites/config@2023-12-01' = if (!empty(assetEmailCooldown) || !empty(weeklyReportSettings) || tradingEngineConnectionString != '' || configureEntraAuth || applicationInsightsConnectionString != '' || priceCollectionEnabled || recommendationsEnabled || notificationsEnabled || etoroMarketDataApiKey != '' || etoroMarketDataUserKey != '' || !empty(marketDataExchangeMap) || !empty(marketDataQuoteCurrencyMap) || !empty(priceCollectionExchangeSessions) || acsEmailConnectionString != '' || acsEmailSenderAddress != '' || !empty(acsEmailRecipientAddresses)) {
  parent: webApp
  name: 'appsettings'
  properties: union(
    { Deployment__Environment: deploymentEnvironment },
    { Notifications__AssetEmailCooldownJson: empty(assetEmailCooldown) ? '' : string(assetEmailCooldown) },
    weeklyReportAppSettings,
    weeklyReportRecipientSettings,
    tradingEngineConnectionString != ''
      ? {
          ConnectionStrings__TradingEngine: tradingEngineConnectionString
          Diagnostics__DatabaseProbeKey: databaseProbeKey
        }
      : {},
    configureEntraAuth
      ? {
          OVERRIDE_USE_MI_FIC_ASSERTION_CLIENTID: easyAuthIdentity.?properties.clientId ?? ''
          Authentication__EasyAuth__TrustPlatformHeaders: 'true'
        }
      : {},
    applicationInsightsConnectionString != ''
      ? {
          APPLICATIONINSIGHTS_CONNECTION_STRING: applicationInsightsConnectionString
        }
      : {},
    etoroMarketDataApiKey != ''
      ? {
          EToro__MarketData__ApiKey: etoroMarketDataApiKey
        }
      : {},
    etoroMarketDataUserKey != ''
      ? {
          EToro__MarketData__UserKey: etoroMarketDataUserKey
        }
      : {},
    exchangeMapSettings,
    quoteCurrencyMapJsonSetting,
    quoteCurrencyMapFlattenedSettings,
    exchangeSessionSettings,
    priceCollectionEnabled
      ? {
          PriceCollection__Enabled: 'true'
        }
      : {},
    acsEmailConnectionString != ''
      ? {
          Notifications__Email__ConnectionString: acsEmailConnectionString
        }
      : {},
    acsEmailSenderAddress != ''
      ? {
          Notifications__Email__SenderAddress: acsEmailSenderAddress
        }
      : {},
    emailRecipientSettings,
    recommendationsEnabled
      ? {
          Recommendations__Enabled: 'true'
        }
      : {},
    notificationsEnabled
      ? {
          Notifications__Enabled: 'true'
        }
      : {}
  )
}

resource webAppSlotConfigNames 'Microsoft.Web/sites/config@2023-12-01' = if (configureEntraAuth) {
  parent: webApp
  name: 'slotConfigNames'
  properties: {
    appSettingNames: [
      'OVERRIDE_USE_MI_FIC_ASSERTION_CLIENTID'
    ]
  }
}

resource webAppAuth 'Microsoft.Web/sites/config@2023-12-01' = if (configureEntraAuth) {
  parent: webApp
  name: 'authsettingsV2'
  properties: {
    platform: {
      enabled: true
    }
    globalValidation: {
      requireAuthentication: true
      unauthenticatedClientAction: 'Return401'
      redirectToProvider: 'azureactivedirectory'
      excludedPaths: [
        '/health'
        '/health/database'
        '/health/price-collection'
        '/version'
        '/signin.html'
        '/css/app.css'
        '/favicon.ico'
      ]
    }
    httpSettings: {
      requireHttps: true
      forwardProxy: {
        convention: 'NoProxy'
      }
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: entraAuthClientId
          clientSecretSettingName: 'OVERRIDE_USE_MI_FIC_ASSERTION_CLIENTID'
          openIdIssuer: '${environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'
        }
        validation: {
          allowedAudiences: [
            'api://${entraAuthClientId}'
            entraAuthClientId
          ]
          defaultAuthorizationPolicy: {
            allowedPrincipals: {
              identities: entraAuthAllowedPrincipalIds
            }
          }
        }
      }
    }
    login: {
      tokenStore: {
        enabled: true
      }
    }
  }
}

resource webAppLogs 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: webApp
  name: 'logs'
  properties: {
    applicationLogs: {
      fileSystem: {
        level: 'Information'
      }
    }
    httpLogs: {
      fileSystem: {
        enabled: true
        retentionInDays: 7
        retentionInMb: 35
      }
    }
    detailedErrorMessages: {
      enabled: true
    }
  }
}

resource ftpPublishingPolicy 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: webApp
  name: 'ftp'
  properties: {
    allow: false
  }
}

resource scmPublishingPolicy 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2023-12-01' = {
  parent: webApp
  name: 'scm'
  properties: {
    allow: false
  }
}

output webAppName string = webApp.name
output defaultHostName string = webApp.properties.defaultHostName
output principalId string = webApp.identity.principalId
output easyAuthIdentityName string = easyAuthIdentity.?name ?? ''
output easyAuthIdentityPrincipalId string = easyAuthIdentity.?properties.principalId ?? ''
