import importlib.util
import json
import os
import re
import sys


def settings_from_environment(env):
    required = {
        'AZURE_SQL_ENTRA_ADMIN_LOGIN': 'sqlEntraAdminLogin',
        'AZURE_SQL_ENTRA_ADMIN_OBJECT_ID': 'sqlEntraAdminObjectId',
        'AZURE_SQL_ENTRA_ADMIN_PRINCIPAL_TYPE': 'sqlEntraAdminPrincipalType',
        'AZURE_DATABASE_PROBE_KEY': 'databaseProbeKey',
        'AZURE_ENTRA_AUTH_CLIENT_ID': 'entraAuthClientId',
    }
    settings = {}
    for name, key in required.items():
        if not env.get(name, '').strip():
            raise ValueError('Required production configuration is missing.')
        settings[key] = env[name]
    guid = r'[a-fA-F0-9]{8}(-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}'
    for key in ('sqlEntraAdminObjectId', 'entraAuthClientId'):
        if not re.fullmatch(guid, settings[key]):
            raise ValueError('Invalid identity configuration.')
    if settings['sqlEntraAdminPrincipalType'] not in ('User', 'Group', 'Application'):
        raise ValueError('Invalid administrator principal type.')
    if len(settings['databaseProbeKey']) < 32:
        raise ValueError('Use an independent random probe key of at least 32 characters.')
    principals = json.loads(env.get('AZURE_ENTRA_AUTH_ALLOWED_PRINCIPALS', '[]'))
    if not isinstance(principals, list) or not principals or any(
            not isinstance(p, str) or not re.fullmatch(guid, p) for p in principals):
        raise ValueError('Invalid production principal allowlist.')
    settings['entraAuthAllowedPrincipalIds'] = principals
    for name, key in {
        'ETORO_MARKET_DATA_API_KEY': 'etoroMarketDataApiKey',
        'ETORO_MARKET_DATA_USER_KEY': 'etoroMarketDataUserKey',
        'ACS_EMAIL_CONNECTION_STRING': 'acsEmailConnectionString',
        'ACS_EMAIL_SENDER_ADDRESS': 'acsEmailSenderAddress',
        'ACS_EMAIL_RECIPIENT_ADDRESSES': 'acsEmailRecipientAddresses',
    }.items():
        settings[key] = env.get(name, '')
    for name, key in {
        'ETORO_MARKET_DATA_EXCHANGE_MAP': 'marketDataExchangeMap',
        'ETORO_MARKET_DATA_QUOTE_CURRENCY_MAP': 'marketDataQuoteCurrencyMap',
        'PRICE_COLLECTION_EXCHANGE_SESSIONS': 'priceCollectionExchangeSessions',
        'ASSET_EMAIL_COOLDOWN': 'assetEmailCooldown',
        'WEEKLY_REPORT_SETTINGS': 'weeklyReportSettings',
    }.items():
        settings[key] = json.loads(env.get(name) or '{}')
        if not isinstance(settings[key], dict):
            raise ValueError('Private settings must be JSON objects.')
    parameters = {'settings': {'value': settings}}
    database_verified = env.get('PRODUCTION_DATABASE_VERIFIED') or 'false'
    if database_verified not in ('true', 'false'):
        raise ValueError('Database verification must be true or false.')
    parameters['manageDatabase'] = {'value': database_verified == 'true'}
    for name, key in {
        'ENABLE_PRICE_COLLECTION': 'enablePriceCollection',
        'ENABLE_RECOMMENDATIONS': 'enableRecommendations',
        'ENABLE_NOTIFICATIONS': 'enableNotifications',
        'ENABLE_PIPELINE_FAILURE_ALERTS': 'enablePipelineFailureAlerts',
    }.items():
        value = env.get(name) or 'false'
        if value not in ('true', 'false'):
            raise ValueError('Enablement values must be true or false.')
        parameters[key] = {'value': value == 'true'}
    if parameters['enablePriceCollection']['value']:
        for key in ('etoroMarketDataApiKey', 'etoroMarketDataUserKey', 'marketDataExchangeMap', 'priceCollectionExchangeSessions'):
            if not settings[key]:
                raise ValueError('Collection requires keys, exchange mappings and sessions.')
        if env.get('PRODUCTION_CUTOVER_APPROVED') != 'true':
            raise ValueError('Approve the quota and cutover plan before enabling collection.')
    if parameters['enableNotifications']['value']:
        for key in ('acsEmailConnectionString', 'acsEmailSenderAddress', 'acsEmailRecipientAddresses', 'assetEmailCooldown'):
            if not settings[key]:
                raise ValueError('Delivery requires email settings and an explicit cooldown policy.')
    weekly = settings['weeklyReportSettings']
    if any(parameters[name]['value'] for name in ('enablePriceCollection', 'enableRecommendations', 'enableNotifications')) or weekly.get('enabled'):
        if database_verified != 'true':
            raise ValueError('Verify the copied database before enabling production workers.')
    if weekly.get('enabled') and env.get('PRODUCTION_CUTOVER_APPROVED') != 'true':
        raise ValueError('Approve cutover before enabling weekly reports.')
    spec = importlib.util.spec_from_file_location('weekly', os.path.join(os.path.dirname(__file__), 'validate-weekly-report-settings.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    module.validate(weekly, settings['acsEmailConnectionString'], settings['acsEmailSenderAddress'])
    return {'$schema': 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#',
            'contentVersion': '1.0.0.0', 'parameters': parameters}


if __name__ == '__main__':
    try:
        parameters = settings_from_environment(os.environ)
        descriptor = os.open(sys.argv[1], os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(descriptor, 'w') as output:
            json.dump(parameters, output)
    except (ValueError, TypeError, OSError, IndexError):
        print('::error::Invalid production configuration; see the setup runbook. Values are not printed.', file=sys.stderr)
        sys.exit(1)
