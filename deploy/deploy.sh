#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
chmod 700 .
umask 077
if [[ ! -f .env ]]; then
  for key in POSTGRES_PASSWORD RABBITMQ_PASSWORD KEYCLOAK_PASSWORD DEMO_PASSWORD DEMO_CLIENT_SECRET; do
    printf '%s=%s\n' "$key" "$(openssl rand -hex 24)"
  done > .env
fi
set -a
source .env
set +a
# Reuse the checked-in topology/realm without their local-demo credentials.
python3 - <<'PY'
import json, os
from pathlib import Path
realm = json.loads(Path("docker/keycloak/cloudswitch-realm.json").read_text())
for user in realm["users"]:
    for credential in user["credentials"]:
        credential["value"] = os.environ["DEMO_PASSWORD"]
for client in realm["clients"]:
    if client["clientId"] == "cloudswitch-dev":
        client["secret"] = os.environ["DEMO_CLIENT_SECRET"]
Path(".realm.json").write_text(json.dumps(realm))
definitions = json.loads(Path("docker/rabbitmq/definitions.json").read_text())
definitions.pop("users", None)
definitions.pop("permissions", None)
Path(".rabbit-definitions.json").write_text(json.dumps(definitions))
PY
# Bind-mounted files must be readable inside containers; parent directory is private.
chmod 644 .realm.json .rabbit-definitions.json
printf 'IMAGE_PREFIX=%s\nIMAGE_TAG=%s\n' "$1" "$2" > .release
export DOCKER_CONFIG="$(mktemp -d)"
trap 'rm -rf "$DOCKER_CONFIG"' EXIT
docker login ghcr.io -u "$3" --password-stdin
dc=(docker compose --project-directory "$PWD" -p cloudswitch-demo --env-file .env --env-file .release -f deploy/compose.yaml)
"${dc[@]}" pull
"${dc[@]}" up -d --wait --wait-timeout 300 postgres rabbitmq keycloak
"${dc[@]}" exec -T rabbitmq rabbitmqctl import_definitions /etc/rabbitmq/definitions.json
"${dc[@]}" stop api worker
"${dc[@]}" run --rm --no-deps api CloudSwitch.Api.dll --migrate
"${dc[@]}" up -d --no-deps api worker
curl --fail --silent --show-error --retry 30 --retry-all-errors --retry-delay 3 --max-time 5 http://127.0.0.1:5080/health/ready
"${dc[@]}" ps --status running --services | grep -qx worker
"${dc[@]}" ps
