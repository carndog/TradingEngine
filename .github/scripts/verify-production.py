import json
import os
import re
import sys
import time
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ValueError('Probe redirects are not allowed.')


def request(path, key=None):
    host = os.environ['AZURE_WEBAPP_HOSTNAME']
    if not re.fullmatch(r'app-tradingengine-prod-[a-z0-9]+\.azurewebsites\.net', host):
        raise ValueError('Invalid production hostname.')
    headers = {'X-Database-Probe-Key': key} if key else {}
    req = urllib.request.Request(f'https://{host}/{path}', headers=headers)
    with urllib.request.build_opener(NoRedirect).open(req, timeout=20) as response:
        return json.load(response)


def verify():
    expected = os.environ['RELEASE_SHA']
    for attempt in range(12):
        try:
            identity = request('version')
            healthy = request('health').get('status') == 'Healthy'
            if (identity.get('commit') == expected and expected in identity.get('version', '')
                    and identity.get('deploymentEnvironment') == 'Production' and healthy):
                break
        except (OSError, ValueError):
            pass
        if attempt == 11:
            raise ValueError('Health, production label or exact version verification failed.')
        time.sleep(10)
    key = os.environ.get('AZURE_DATABASE_PROBE_KEY')
    if not key:
        raise ValueError('Database verification key is required.')
    if request('health/database', key).get('status') != 'Healthy':
        raise ValueError('Database verification failed.')
    print('Production health, exact release, environment label and database connectivity verified.')


if __name__ == '__main__':
    try:
        verify()
    except (OSError, ValueError, KeyError):
        print('::error::Production verification failed. Inspect private diagnostics; response bodies and keys are not printed.', file=sys.stderr)
        sys.exit(1)
