import copy
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parent


def load(name):
    spec = importlib.util.spec_from_file_location(name, ROOT / f'{name}.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


release = load('production-release')
runtime = load('production-runtime')
settings = load('production-settings')
probe = load('verify-production')
copy_database = load('copy-production-database')


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.sha = 'a' * 40
        self.run = {'repository': {'full_name': 'example/engine'}, 'path': '.github/workflows/deploy-development.yml',
                    'head_branch': 'main', 'event': 'push', 'status': 'completed', 'conclusion': 'success', 'head_sha': self.sha}
        self.jobs = [{'name': name, 'conclusion': 'success'} for name in ('Build and test', 'Deploy to development')]
        self.artifacts = [{'id': 42, 'name': 'api-package', 'expired': False, 'workflow_run': {'head_sha': self.sha}}]

    def validate(self):
        return release.validate_run(self.run, self.jobs, self.artifacts, 'example/engine')

    def test_accepts_verified_release(self):
        self.assertEqual(self.validate(), (self.sha, 42))

    def test_rejects_untrusted_or_unverified_runs(self):
        for key, value in [('repository', {'full_name': 'other/engine'}), ('path', 'other.yml'),
                           ('head_branch', 'feature'), ('event', 'pull_request'), ('status', 'in_progress'),
                           ('conclusion', 'failure'), ('head_sha', 'main')]:
            with self.subTest(key=key):
                original = copy.deepcopy(self.run)
                self.run[key] = value
                with self.assertRaises(ValueError):
                    self.validate()
                self.run = original

    def test_rejects_skipped_deployment(self):
        self.jobs[1]['conclusion'] = 'skipped'
        with self.assertRaises(ValueError):
            self.validate()

    def test_rejects_missing_or_expired_artifact(self):
        self.artifacts[0]['expired'] = True
        with self.assertRaises(ValueError):
            self.validate()
        self.artifacts = []
        with self.assertRaises(ValueError):
            self.validate()

    def test_rejects_wrong_artifact_commit(self):
        self.artifacts[0]['workflow_run']['head_sha'] = 'b' * 40
        with self.assertRaises(ValueError):
            self.validate()

    def test_detects_payload_tampering_and_wrong_release(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            for name in release.PAYLOADS:
                (directory / name).write_text('synthetic package')
            (directory / 'release.json').write_text(json.dumps(release.manifest(directory, self.sha)))
            release.verify_package(directory, self.sha)
            with self.assertRaises(ValueError):
                release.verify_package(directory, 'b' * 40)
            (directory / 'efbundle').write_text('modified migration')
            with self.assertRaises(ValueError):
                release.verify_package(directory, self.sha)


class ProductionRuntimeTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.package = Path(temporary.name, 'api.zip')
        self.enterContext(patch.dict(os.environ, RESOURCE_GROUP='synthetic-group', AZURE_WEBAPP_NAME='synthetic-app'))
        self.azure = self.enterContext(patch.object(runtime.subprocess, 'run'))
        self.azure.return_value.stdout = 'dotnet|11\n'

    def write_package(self, version='11.0', **overrides):
        options = {'tfm': f'net{version}', 'frameworks': [
            {'name': 'Microsoft.NETCore.App', 'version': f'{version}.0'},
            {'name': 'Microsoft.AspNetCore.App', 'version': f'{version}.0'}]}
        with ZipFile(self.package, 'w') as archive:
            archive.writestr(runtime.CONFIG, json.dumps({'runtimeOptions': options | overrides}))

    def test_matching_stacks_use_the_selected_app_and_support_future_releases(self):
        for version, stack in [('10.0', 'DOTNETCORE|10.0'), ('11.0', 'dotnet|11\n'), ('12.0', 'DotNet|12.0')]:
            with self.subTest(stack=stack):
                self.write_package(version)
                self.azure.return_value.stdout = stack
                runtime.verify(self.package)
        self.azure.assert_called_with(
            ['az', 'webapp', 'config', 'show', '--resource-group', 'synthetic-group',
             '--name', 'synthetic-app', '--query', 'linuxFxVersion', '--output', 'tsv', '--only-show-errors'],
            capture_output=True, text=True, check=True, timeout=60)

    def test_single_framework_accepts_managed_patch_updates(self):
        options = {'tfm': 'net11.0', 'framework': {'name': 'Microsoft.AspNetCore.App', 'version': '11.0.1'}}
        with ZipFile(self.package, 'w') as archive:
            archive.writestr(runtime.CONFIG, json.dumps({'runtimeOptions': options}))
        runtime.verify(self.package)

    def test_mismatch_blocks_upgrade_rollback_and_different_minor(self):
        for version, stack in [('11.0', 'DOTNETCORE|10.0'), ('10.0', 'dotnet|11'), ('11.0', 'dotnet|11.1')]:
            with self.subTest(version=version, stack=stack):
                self.write_package(version)
                self.azure.return_value.stdout = stack
                with self.assertRaisesRegex(ValueError, 'Package requires .*Production is configured for'):
                    runtime.verify(self.package)

    def test_unknown_or_missing_stack_is_rejected_without_echoing_it(self):
        self.write_package()
        for stack in ('', 'None', 'DOCKER|private-image', 'dotnet|11-preview', 'dotnet|11\ndotnet|10'):
            with self.subTest(stack=stack):
                self.azure.return_value.stdout = stack
                with self.assertRaisesRegex(ValueError, '^Cannot verify the Production App Service .NET runtime[.]$'):
                    runtime.verify(self.package)

    def test_failed_azure_lookup_blocks_deployment(self):
        self.write_package()
        for error in (subprocess.CalledProcessError(1, 'az'), subprocess.TimeoutExpired('az', 60)):
            with self.subTest(error=error):
                self.azure.side_effect = error
                with self.assertRaisesRegex(ValueError, 'Cannot verify the Production'):
                    runtime.verify(self.package)

    def test_unreadable_missing_or_duplicate_config_stops_before_azure(self):
        self.package.write_bytes(b'invalid archive')
        with self.assertRaises(ValueError):
            runtime.verify(self.package)
        for name, content in [('other.runtimeconfig.json', '{}'), (runtime.CONFIG, '{'), (runtime.CONFIG, '{}')]:
            with self.subTest(name=name, content=content):
                with ZipFile(self.package, 'w') as archive:
                    archive.writestr(name, content)
                with self.assertRaises(ValueError):
                    runtime.verify(self.package)
        self.write_package()
        with ZipFile(self.package, 'a') as archive, self.assertWarns(UserWarning):
            archive.writestr(runtime.CONFIG, archive.read(runtime.CONFIG))
        with self.assertRaises(ValueError):
            runtime.verify(self.package)
        self.azure.assert_not_called()

    def test_invalid_or_conflicting_framework_data_stops_before_azure(self):
        for overrides in [{'tfm': 'netinvalid'}, {'tfm': 'net10.0'}, {'frameworks': []},
                          {'frameworks': [{'name': 'Microsoft.NETCore.App', 'version': 'bad'}]},
                          {'frameworks': [{'name': 'Microsoft.NETCore.App', 'version': '11.0.0'},
                                          {'name': 'Microsoft.AspNetCore.App', 'version': '10.0.0'}]}]:
            with self.subTest(overrides=overrides):
                self.write_package(**overrides)
                with self.assertRaises(ValueError):
                    runtime.verify(self.package)
        self.azure.assert_not_called()


class SettingsTests(unittest.TestCase):
    def setUp(self):
        self.env = {
            'AZURE_SQL_ENTRA_ADMIN_LOGIN': 'synthetic-admin',
            'AZURE_SQL_ENTRA_ADMIN_OBJECT_ID': '00000000-0000-0000-0000-000000000001',
            'AZURE_SQL_ENTRA_ADMIN_PRINCIPAL_TYPE': 'Group',
            'AZURE_ENTRA_AUTH_CLIENT_ID': '00000000-0000-0000-0000-000000000002',
            'AZURE_ENTRA_AUTH_ALLOWED_PRINCIPALS': '["00000000-0000-0000-0000-000000000003"]',
            'AZURE_DATABASE_PROBE_KEY': 'synthetic-only-' * 4,
        }

    def test_bootstrap_disables_collection_and_email(self):
        result = settings.settings_from_environment(self.env)['parameters']
        for name in ('enablePriceCollection', 'enableRecommendations', 'enableNotifications'):
            self.assertFalse(result[name]['value'])
        self.assertEqual(result['settings']['value']['weeklyReportSettings'], {})

    def test_rejects_missing_identity_and_invalid_allowlist(self):
        for name, value in [('AZURE_ENTRA_AUTH_CLIENT_ID', ''), ('AZURE_ENTRA_AUTH_ALLOWED_PRINCIPALS', '[]'),
                            ('AZURE_SQL_ENTRA_ADMIN_PRINCIPAL_TYPE', 'invalid'), ('ENABLE_NOTIFICATIONS', 'yes')]:
            with self.subTest(name=name), self.assertRaises(ValueError):
                settings.settings_from_environment(self.env | {name: value})

    def test_collection_requires_configuration_and_cutover(self):
        self.env['ENABLE_PRICE_COLLECTION'] = 'true'
        with self.assertRaises(ValueError):
            settings.settings_from_environment(self.env)
        self.env.update({'ETORO_MARKET_DATA_API_KEY': 'synthetic', 'ETORO_MARKET_DATA_USER_KEY': 'synthetic',
                         'ETORO_MARKET_DATA_EXCHANGE_MAP': '{"SYN":["Synthetic"]}',
                         'PRICE_COLLECTION_EXCHANGE_SESSIONS': '{"SYN":{"alwaysOpen":true}}'})
        with self.assertRaises(ValueError):
            settings.settings_from_environment(self.env)
        self.env['PRODUCTION_CUTOVER_APPROVED'] = 'true'
        self.env['PRODUCTION_DATABASE_VERIFIED'] = 'true'
        self.assertTrue(settings.settings_from_environment(self.env)['parameters']['enablePriceCollection']['value'])

    def test_recommendations_cannot_start_on_unverified_copy(self):
        with self.assertRaises(ValueError):
            settings.settings_from_environment(self.env | {'ENABLE_RECOMMENDATIONS': 'true'})

    def test_bootstrap_does_not_create_empty_destination_database(self):
        parameters = settings.settings_from_environment(self.env)['parameters']
        self.assertFalse(parameters['manageDatabase']['value'])

    def test_notifications_require_explicit_policy(self):
        self.env.update({'ENABLE_NOTIFICATIONS': 'true', 'ACS_EMAIL_CONNECTION_STRING': 'synthetic',
                         'ACS_EMAIL_SENDER_ADDRESS': 'sender@example.invalid', 'ACS_EMAIL_RECIPIENT_ADDRESSES': 'recipient@example.invalid'})
        with self.assertRaises(ValueError):
            settings.settings_from_environment(self.env)

    def test_error_does_not_echo_private_value(self):
        with tempfile.TemporaryDirectory() as temporary:
            result = subprocess.run(['python3', str(ROOT / 'production-settings.py'), str(Path(temporary, 'params'))],
                                    env=os.environ | self.env | {'WEEKLY_REPORT_SETTINGS': 'private-invalid-json'},
                                    capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertNotIn('private-invalid-json', result.stdout + result.stderr)


class TargetTests(unittest.TestCase):
    def test_development_target_rejected_before_azure_call(self):
        result = subprocess.run(['bash', str(ROOT / 'production-target.sh')],
                                env=os.environ | {'RESOURCE_GROUP': 'rg-tradingengine-dev', 'AZURE_SUBSCRIPTION_ID': 'synthetic'},
                                capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Invalid production resource group', result.stderr)


class CopyTests(unittest.TestCase):
    def setUp(self):
        self.source = {'state': 'Stopped', 'resourceGroup': 'rg-tradingengine-dev', 'tags': {'environment': 'dev'}}
        self.destination = {'state': 'Stopped', 'resourceGroup': 'rg-tradingengine-prod', 'tags': {'environment': 'prod'}}
        self.database = {'status': 'Online', 'sku': {'tier': 'Basic'}}
        self.source_resource = {'properties': {'state': 'Stopped', 'resourceGroup': 'rg-tradingengine-dev'},
                                'tags': {'environment': 'dev'}}
        self.destination_resource = {'properties': {'state': 'Stopped', 'resourceGroup': 'rg-tradingengine-prod'},
                                     'tags': {'environment': 'prod'}}

    def test_ReadApp_ArmResponse_UsesOnlyGetAndPreservesValidationFields(self):
        response = subprocess.CompletedProcess([], 0, json.dumps(self.source_resource), '')
        with patch.object(copy_database.subprocess, 'run', return_value=response) as command:
            app = copy_database.read_app('synthetic-subscription', 'rg-tradingengine-dev',
                                         'app-tradingengine-dev-synthetic')
        self.assertEqual(app, self.source)
        command.assert_called_once_with(
            ['az', 'rest', '--method', 'get', '--url',
             'https://management.azure.com/subscriptions/synthetic-subscription/resourceGroups/'
             'rg-tradingengine-dev/providers/Microsoft.Web/sites/app-tradingengine-dev-synthetic?api-version=2023-12-01',
             '--output', 'json', '--only-show-errors'], capture_output=True, text=True, timeout=1800)

    def test_CopyDatabase_UnsafeArmResponse_StopsBeforeMutation(self):
        for target in (0, 1):
            for field, value in (('state', 'Running'), ('resourceGroup', 'other-group'),
                                 ('state', None), ('properties', None), ('tags', None),
                                 ('tags', {'environment': 'other'})):
                with self.subTest(target=target, field=field, value=value):
                    apps = copy.deepcopy([self.source_resource, self.destination_resource])
                    if field in ('properties', 'tags'):
                        apps[target][field] = value
                    else:
                        apps[target]['properties'][field] = value
                    replies = [{'id': 'synthetic-subscription'}, *apps, self.database, []]
                    with patch.object(copy_database, 'az', side_effect=replies) as azure:
                        with self.assertRaises(ValueError):
                            copy_database.copy_database(self.copy_environment())
                    self.assertFalse(any('copy' in call.args or 'update' in call.args
                                         for call in azure.call_args_list))

    def test_CopyDatabase_AppReadDenied_StopsBeforeMutationWithoutLeakingDiagnostics(self):
        responses = [subprocess.CompletedProcess([], 0, '{"id":"synthetic-subscription"}', ''),
                     subprocess.CompletedProcess([], 1, '', 'private Azure response')]
        with patch.object(copy_database.subprocess, 'run', side_effect=responses) as command:
            with self.assertRaisesRegex(ValueError, 'Azure operation failed') as error:
                copy_database.copy_database(self.copy_environment())
        self.assertNotIn('private Azure response', str(error.exception))
        self.assertEqual(command.call_count, 2)
        self.assertEqual(command.call_args.args[0][1:4], ['rest', '--method', 'get'])

    def test_copy_requires_stopped_source_and_destination(self):
        for app in (self.source, self.destination):
            app['state'] = 'Running'
            with self.assertRaises(ValueError):
                copy_database.validate(self.source, self.destination, self.database, [])
            app['state'] = 'Stopped'

    def test_copy_rejects_existing_destination(self):
        for name in ('sqldb-tradingengine-prod', 'SQLDB-TRADINGENGINE-PROD'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                copy_database.validate(self.source, self.destination, self.database, [{'name': name}])

    def test_copy_rejects_swapped_environments(self):
        with self.assertRaises(ValueError):
            copy_database.validate(self.destination, self.source, self.database, [])

    def test_copy_accepts_quiesced_basic_source_and_absent_destination(self):
        copy_database.validate(self.source, self.destination, self.database, [])

    def copy_environment(self):
        return {'COPY_WINDOW_APPROVED': 'true', 'PRODUCTION_COST_APPROVED': 'true',
                'DEVELOPMENT_DEPLOYMENT_HOLD': 'true',
                'AZURE_SUBSCRIPTION_ID': 'synthetic-subscription',
                'SOURCE_WEBAPP_NAME': 'app-tradingengine-dev-synthetic',
                'DESTINATION_WEBAPP_NAME': 'app-tradingengine-prod-synthetic',
                'SOURCE_SQL_SERVER_NAME': 'sql-tradingengine-dev-synthetic',
                'DESTINATION_SQL_SERVER_NAME': 'sql-tradingengine-prod-synthetic'}

    def test_missing_approval_cannot_contact_azure(self):
        for name in ('COPY_WINDOW_APPROVED', 'PRODUCTION_COST_APPROVED', 'DEVELOPMENT_DEPLOYMENT_HOLD'):
            with patch.object(copy_database, 'az') as azure, self.assertRaises(ValueError):
                copy_database.copy_database(self.copy_environment() | {name: 'false'})
            azure.assert_not_called()

    def test_wrong_subscription_cannot_read_or_copy_databases(self):
        with patch.object(copy_database, 'az', return_value={'id': 'other-subscription'}) as azure:
            with self.assertRaises(ValueError):
                copy_database.copy_database(self.copy_environment())
            self.assertEqual(azure.call_args_list, [unittest.mock.call('account', 'show')])

    def test_existing_destination_stops_before_mutation(self):
        replies = [{'id': 'synthetic-subscription'}, self.source_resource, self.destination_resource,
                   self.database, [{'name': 'sqldb-tradingengine-prod'}]]
        with patch.object(copy_database, 'az', side_effect=replies) as azure:
            with self.assertRaises(ValueError):
                copy_database.copy_database(self.copy_environment())
            self.assertTrue(all(call.args[:2] in (('account', 'show'), ('rest', '--method'), ('sql', 'db'))
                                for call in azure.call_args_list))
            self.assertFalse(any('copy' in call.args or 'update' in call.args for call in azure.call_args_list))

    def test_copy_uses_isolated_targets_and_tags_only_online_destination(self):
        replies = [{'id': 'synthetic-subscription'}, self.source_resource, self.destination_resource,
                   self.database, [], {}, {'status': 'Copying'}, {'status': 'Online'}, {}]
        with patch.object(copy_database, 'az', side_effect=replies) as azure, patch.object(copy_database.time, 'sleep'):
            copy_database.copy_database(self.copy_environment())
        for group, app_name in (('rg-tradingengine-dev', 'app-tradingengine-dev-synthetic'),
                                ('rg-tradingengine-prod', 'app-tradingengine-prod-synthetic')):
            azure.assert_any_call('rest', '--method', 'get', '--url',
                                  'https://management.azure.com/subscriptions/synthetic-subscription/'
                                  f'resourceGroups/{group}/providers/Microsoft.Web/sites/{app_name}?api-version=2023-12-01')
        self.assertFalse(any(call.args[0] == 'webapp' for call in azure.call_args_list))
        azure.assert_any_call('sql', 'db', 'copy', '--resource-group', 'rg-tradingengine-dev',
                              '--server', 'sql-tradingengine-dev-synthetic', '--name', 'sqldb-tradingengine-dev',
                              '--dest-resource-group', 'rg-tradingengine-prod',
                              '--dest-server', 'sql-tradingengine-prod-synthetic', '--dest-name', 'sqldb-tradingengine-prod')
        mutations = [call for call in azure.call_args_list if 'copy' in call.args or 'update' in call.args]
        self.assertEqual(len(mutations), 2)
        self.assertEqual(mutations[-1].args[2], 'update')

    def test_copy_failure_does_not_delete_or_restart_resources(self):
        replies = [{'id': 'synthetic-subscription'}, self.source_resource, self.destination_resource,
                   self.database, [], ValueError('synthetic Azure failure')]
        with patch.object(copy_database, 'az', side_effect=replies) as azure:
            with self.assertRaises(ValueError):
                copy_database.copy_database(self.copy_environment())
        self.assertFalse(any('delete' in call.args or 'start' in call.args or 'update' in call.args
                             for call in azure.call_args_list))


class ProbeTests(unittest.TestCase):
    def test_redirect_cannot_forward_probe_key(self):
        with self.assertRaises(ValueError):
            probe.NoRedirect().redirect_request(None, None, 302, '', {}, 'https://other.example')

    def test_requires_exact_commit_label_health_and_database(self):
        sha = 'a' * 40
        identity = {'commit': sha, 'version': f'1.0+{sha}', 'deploymentEnvironment': 'Production'}
        env = {'RELEASE_SHA': sha, 'AZURE_DATABASE_PROBE_KEY': 'synthetic-only'}
        with patch.dict(os.environ, env), patch.object(probe, 'request', side_effect=[identity, {'status': 'Healthy'}, {'status': 'Healthy'}]) as request:
            probe.verify()
            request.assert_called_with('health/database', 'synthetic-only')

    def test_rejects_wrong_environment_without_database_probe(self):
        identity = {'commit': 'a' * 40, 'version': '1.0+' + 'a' * 40, 'deploymentEnvironment': 'Development'}
        with patch.dict(os.environ, {'RELEASE_SHA': 'a' * 40}), patch.object(probe.time, 'sleep'), patch.object(
                probe, 'request', side_effect=[identity, {'status': 'Healthy'}] * 12) as request:
            with self.assertRaises(ValueError):
                probe.verify()
            self.assertEqual(request.call_count, 24)

    def test_rejects_unhealthy_database(self):
        sha = 'a' * 40
        identity = {'commit': sha, 'version': f'1.0+{sha}', 'deploymentEnvironment': 'Production'}
        with patch.dict(os.environ, {'RELEASE_SHA': sha, 'AZURE_DATABASE_PROBE_KEY': 'synthetic-only'}), patch.object(
                probe, 'request', side_effect=[identity, {'status': 'Healthy'}, {'status': 'Unhealthy'}]):
            with self.assertRaises(ValueError):
                probe.verify()


if __name__ == '__main__':
    unittest.main()
