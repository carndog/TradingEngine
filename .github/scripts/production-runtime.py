import json
import os
from pathlib import Path
import re
import subprocess
import sys
from zipfile import BadZipFile, ZipFile


CONFIG = 'TradingEngine.Api.runtimeconfig.json'


def package_runtime(package):
    with ZipFile(package) as archive:
        entries = [item for item in archive.infolist() if item.filename == CONFIG]
        if len(entries) != 1 or entries[0].file_size > 65536:
            raise ValueError
        options = json.loads(archive.read(entries[0]))['runtimeOptions']

    target = re.fullmatch(r'net([1-9][0-9]*\.[0-9]+)', options['tfm'])
    if not target or 'includedFrameworks' in options:
        raise ValueError
    if 'framework' in options and 'frameworks' in options:
        raise ValueError
    frameworks = options['frameworks'] if 'frameworks' in options else [options['framework']]
    if not isinstance(frameworks, list) or not frameworks:
        raise ValueError

    names = set()
    for framework in frameworks:
        name = framework['name']
        version = re.fullmatch(r'([0-9]+\.[0-9]+)\.[0-9]+', framework['version'])
        if name not in ('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App') or name in names:
            raise ValueError
        if not version or version[1] != target[1]:
            raise ValueError
        names.add(name)
    return target[1]


def production_runtime():
    result = subprocess.run(
        ['az', 'webapp', 'config', 'show', '--resource-group', os.environ['RESOURCE_GROUP'],
         '--name', os.environ['AZURE_WEBAPP_NAME'], '--query', 'linuxFxVersion', '--output', 'tsv', '--only-show-errors'],
        capture_output=True, text=True, check=True, timeout=60)
    stack = re.fullmatch(r'dotnet(?:core)?\|([1-9][0-9]*)(?:\.([0-9]+))?', result.stdout.strip(), re.IGNORECASE)
    if not stack:
        raise ValueError
    return f"{stack[1]}.{stack[2] or '0'}"


def verify(package):
    try:
        required = package_runtime(package)
    except (BadZipFile, OSError, KeyError, TypeError, ValueError, RuntimeError):
        raise ValueError(f'Cannot verify {CONFIG} in the API package.') from None
    try:
        configured = production_runtime()
    except (OSError, KeyError, ValueError, subprocess.SubprocessError):
        raise ValueError('Cannot verify the Production App Service .NET runtime.') from None
    if required != configured:
        raise ValueError(f'Package requires .NET {required}, but Production is configured for .NET {configured}. '
                         'Select a matching package or update the App Service runtime first.')
    print(f'Package and Production App Service both target .NET {required}.')


if __name__ == '__main__':
    try:
        verify(Path('deploy/api.zip'))
    except ValueError as error:
        sys.exit(f'::error::Production deployment blocked. {error}')
