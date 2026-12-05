import json
import os
import re
import subprocess
import sys
import time


SOURCE_GROUP = 'rg-tradingengine-dev'
DESTINATION_GROUP = 'rg-tradingengine-prod'
SOURCE_DATABASE = 'sqldb-tradingengine-dev'
DESTINATION_DATABASE = 'sqldb-tradingengine-prod'


def az(*arguments):
    result = subprocess.run(['az', *arguments, '--output', 'json', '--only-show-errors'],
                            capture_output=True, text=True, timeout=1800)
    if result.returncode:
        raise ValueError('Azure operation failed; inspect private Azure diagnostics.')
    return json.loads(result.stdout or 'null')


def read_app(subscription_id, resource_group, name):
    url = (f'https://management.azure.com/subscriptions/{subscription_id}/resourceGroups/{resource_group}'
           f'/providers/Microsoft.Web/sites/{name}?api-version=2023-12-01')
    resource = az('rest', '--method', 'get', '--url', url)
    if (not isinstance(resource, dict) or not isinstance(resource.get('properties'), dict)
            or not isinstance(resource.get('tags'), dict)):
        raise ValueError('Incomplete app resource response.')
    properties = resource['properties']
    return {'state': properties.get('state'), 'resourceGroup': properties.get('resourceGroup') or '',
            'tags': resource['tags']}


def validate(source_app, destination_app, source_db, destination_databases):
    for app, group, label in ((source_app, SOURCE_GROUP, 'dev'), (destination_app, DESTINATION_GROUP, 'prod')):
        if (app.get('state') != 'Stopped' or app.get('resourceGroup', '').lower() != group
                or app.get('tags', {}).get('environment') != label):
            raise ValueError('Stop both apps in their isolated resource groups before copying.')
    if source_db.get('status') != 'Online' or source_db.get('sku', {}).get('tier') != 'Basic':
        raise ValueError('Review the copy plan for an offline or non-Basic source database.')
    if any(database.get('name', '').lower() == DESTINATION_DATABASE for database in destination_databases):
        raise ValueError('Destination already exists. No database is overwritten or deleted.')


def copy_database(env):
    if env.get('COPY_WINDOW_APPROVED') != 'true' or env.get('PRODUCTION_COST_APPROVED') != 'true':
        raise ValueError('Approve the copy window and production cost before copying.')
    if env.get('DEVELOPMENT_DEPLOYMENT_HOLD') != 'true':
        raise ValueError('Hold development deployments and drain in-flight operations before copying.')
    names = {name: env.get(name, '') for name in (
        'SOURCE_WEBAPP_NAME', 'DESTINATION_WEBAPP_NAME', 'SOURCE_SQL_SERVER_NAME', 'DESTINATION_SQL_SERVER_NAME')}
    for name, prefix in (('SOURCE_WEBAPP_NAME', 'app-tradingengine-dev-'),
                         ('DESTINATION_WEBAPP_NAME', 'app-tradingengine-prod-'),
                         ('SOURCE_SQL_SERVER_NAME', 'sql-tradingengine-dev-'),
                         ('DESTINATION_SQL_SERVER_NAME', 'sql-tradingengine-prod-')):
        if not re.fullmatch(prefix + '[a-z0-9]+', names[name]):
            raise ValueError('Invalid source or destination name.')
    print('Checking the Azure subscription.', flush=True)
    account = az('account', 'show')
    if account['id'].lower() != env['AZURE_SUBSCRIPTION_ID'].lower():
        raise ValueError('Unexpected subscription.')
    print('Reading the source app state and environment.', flush=True)
    source_app = read_app(account['id'], SOURCE_GROUP, names['SOURCE_WEBAPP_NAME'])
    print('Reading the destination app state and environment.', flush=True)
    destination_app = read_app(account['id'], DESTINATION_GROUP, names['DESTINATION_WEBAPP_NAME'])
    print('Reading the source database.', flush=True)
    source_db = az('sql', 'db', 'show', '--resource-group', SOURCE_GROUP, '--server', names['SOURCE_SQL_SERVER_NAME'], '--name', SOURCE_DATABASE)
    print('Checking for an existing destination database.', flush=True)
    destinations = az('sql', 'db', 'list', '--resource-group', DESTINATION_GROUP, '--server', names['DESTINATION_SQL_SERVER_NAME'])
    print('Validating stopped apps, source tier and absent destination.', flush=True)
    validate(source_app, destination_app, source_db, destinations)
    print('Starting the database copy.', flush=True)
    az('sql', 'db', 'copy', '--resource-group', SOURCE_GROUP, '--server', names['SOURCE_SQL_SERVER_NAME'],
       '--name', SOURCE_DATABASE, '--dest-resource-group', DESTINATION_GROUP,
       '--dest-server', names['DESTINATION_SQL_SERVER_NAME'], '--dest-name', DESTINATION_DATABASE)
    print('Waiting for the destination database to be online.', flush=True)
    for attempt in range(120):
        copied = az('sql', 'db', 'show', '--resource-group', DESTINATION_GROUP,
                    '--server', names['DESTINATION_SQL_SERVER_NAME'], '--name', DESTINATION_DATABASE)
        if copied.get('status') == 'Online':
            print('Tagging the online destination database.', flush=True)
            az('sql', 'db', 'update', '--resource-group', DESTINATION_GROUP,
               '--server', names['DESTINATION_SQL_SERVER_NAME'], '--name', DESTINATION_DATABASE,
               '--set', 'tags.environment=prod', 'tags.project=trading-engine')
            print('Database copy is online. Keep both apps stopped until baseline and permissions verification is complete.')
            return
        if attempt < 119:
            time.sleep(15)
    raise ValueError('Copy has not reached Online. Inspect the existing destination; do not blindly retry or delete it.')


if __name__ == '__main__':
    try:
        copy_database(os.environ)
    except (ValueError, KeyError, OSError, subprocess.TimeoutExpired):
        print('::error::Copy stopped. Verify the approved maintenance window, stopped apps, source tier and absent destination. Inspect private Azure diagnostics; nothing is automatically deleted, restarted or marked verified.', file=sys.stderr)
        sys.exit(1)
