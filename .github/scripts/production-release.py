import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import urllib.request


PAYLOADS = ('api.zip', 'efbundle', 'migrations.sql')


def validate_run(run, jobs, artifacts, repository):
    if (run.get('repository', {}).get('full_name') != repository
            or run.get('path') != '.github/workflows/deploy-development.yml'
            or run.get('head_branch') != 'main'
            or run.get('event') not in ('push', 'workflow_dispatch')
            or run.get('status') != 'completed' or run.get('conclusion') != 'success'
            or not re.fullmatch(r'[a-f0-9]{40}', run.get('head_sha', ''))):
        raise ValueError('Choose a successful main development run from this repository.')
    for name in ('Build and test', 'Deploy to development'):
        matching = [job for job in jobs if job.get('name') == name]
        if len(matching) != 1 or matching[0].get('conclusion') != 'success':
            raise ValueError('Both build/test and development deployment must succeed.')
    matching = [item for item in artifacts if item.get('name') == 'api-package' and not item.get('expired')]
    if len(matching) != 1 or matching[0].get('workflow_run', {}).get('head_sha') != run['head_sha']:
        raise ValueError('A unique, unexpired package from this commit is required.')
    return run['head_sha'], matching[0]['id']


def manifest(directory, sha):
    if not re.fullmatch(r'[a-f0-9]{40}', sha):
        raise ValueError('Invalid release SHA.')
    return {'commit': sha, 'files': {name: hashlib.sha256((directory / name).read_bytes()).hexdigest() for name in PAYLOADS}}


def verify_package(directory, sha):
    saved = json.loads((directory / 'release.json').read_text())
    if saved != manifest(directory, sha):
        raise ValueError('Package identity or checksums do not match the approved release.')


def api(path):
    repository = os.environ['GITHUB_REPOSITORY']
    request = urllib.request.Request(f'https://api.github.com/repos/{repository}/{path}', headers={
        'Authorization': f'Bearer {os.environ["GH_TOKEN"]}',
        'Accept': 'application/vnd.github+json', 'X-GitHub-Api-Version': '2022-11-28'})
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def select_run(run_id):
    if not re.fullmatch(r'[1-9][0-9]*', run_id):
        raise ValueError('Run ID must be a positive integer.')
    run = api(f'actions/runs/{run_id}')
    attempt = run['run_attempt']
    jobs = api(f'actions/runs/{run_id}/attempts/{attempt}/jobs?per_page=100')['jobs']
    artifacts = api(f'actions/runs/{run_id}/artifacts?per_page=100')['artifacts']
    sha, artifact_id = validate_run(run, jobs, artifacts, os.environ['GITHUB_REPOSITORY'])
    with open(os.environ['GITHUB_OUTPUT'], 'a') as output:
        output.write(f'sha={sha}\nartifact_id={artifact_id}\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('operation', choices=['select', 'manifest', 'verify'])
    parser.add_argument('value')
    parser.add_argument('--directory', type=Path, default=Path('deploy'))
    args = parser.parse_args()
    try:
        if args.operation == 'select':
            select_run(args.value)
        elif args.operation == 'manifest':
            (args.directory / 'release.json').write_text(json.dumps(manifest(args.directory, args.value)))
        else:
            verify_package(args.directory, args.value)
    except (ValueError, OSError, KeyError, TypeError):
        print('::error::Release validation failed. Require a successful development run and its intact release package.', file=sys.stderr)
        sys.exit(1)
