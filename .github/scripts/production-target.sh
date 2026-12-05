set -euo pipefail

: "${AZURE_SUBSCRIPTION_ID:?}"
: "${RESOURCE_GROUP:?}"
[ "$RESOURCE_GROUP" = 'rg-tradingengine-prod' ] || { echo 'Invalid production resource group.' >&2; exit 1; }
subscription=$(az account show --query id -o tsv)
[ "${subscription,,}" = "${AZURE_SUBSCRIPTION_ID,,}" ] || exit 1
case "${1:-}" in ''|app|database) ;; *) exit 1 ;; esac
if [ "${1:-}" != 'app' ]; then
  tag=$(az group show --name "$RESOURCE_GROUP" --query tags.environment -o tsv)
  [ "$tag" = 'prod' ] || { echo 'Production resource-group tag is required.' >&2; exit 1; }
fi

if [ "${1:-}" = 'app' ]; then
  : "${AZURE_WEBAPP_NAME:?}"
  case "$AZURE_WEBAPP_NAME" in app-tradingengine-prod-*) ;; *) exit 1 ;; esac
  app=$(az webapp show --resource-group "$RESOURCE_GROUP" --name "$AZURE_WEBAPP_NAME" -o json)
  jq -e '.tags.environment == "prod" and .httpsOnly == true' <<< "$app" > /dev/null
  hostname=$(jq -r '.defaultHostName' <<< "$app")
  [[ "$hostname" =~ ^app-tradingengine-prod-[a-z0-9]+\.azurewebsites\.net$ ]] || exit 1
  echo "AZURE_WEBAPP_HOSTNAME=$hostname" >> "$GITHUB_ENV"
fi

if [ "${1:-}" = 'database' ]; then
  : "${SQL_SERVER_NAME:?}"
  [ "${SQL_DATABASE_NAME:?}" = 'sqldb-tradingengine-prod' ] || exit 1
  case "$SQL_SERVER_NAME" in sql-tradingengine-prod-*) ;; *) exit 1 ;; esac
  database=$(az sql db show --resource-group "$RESOURCE_GROUP" --server "$SQL_SERVER_NAME" --name "$SQL_DATABASE_NAME" -o json)
  jq -e '.tags.environment == "prod"' <<< "$database" > /dev/null
  fqdn=$(az sql server show --resource-group "$RESOURCE_GROUP" --name "$SQL_SERVER_NAME" --query fullyQualifiedDomainName -o tsv)
  [[ "$fqdn" =~ ^sql-tradingengine-prod-[a-z0-9]+\.database\.windows\.net$ ]] || exit 1
  echo "SQL_SERVER_FQDN=$fqdn" >> "$GITHUB_ENV"
fi
