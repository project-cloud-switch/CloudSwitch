#!/usr/bin/env bash
# Run from the repository root against a local minikube profile only.
set -euo pipefail
cd "$(dirname "$0")/.."
k() { kubectl --context=minikube -n cloudswitch "$@"; }
for service in Api Worker Notifications; do
  image="cloudswitch-$(echo "$service" | tr '[:upper:]' '[:lower:]'):latest"
  docker build -t "$image" -f "src/CloudSwitch.$service/Dockerfile" .
  minikube -p minikube image load --overwrite=true "$image"
done
k create namespace cloudswitch --dry-run=client -o yaml | k apply -f -
k create configmap cloudswitch-db-setup --from-file=permissions.sql=src/CloudSwitch.Persistence/DatabasePermissions.sql --from-file=docker/postgres/notifications-login.sql --from-file=logins.sql=docker/postgres/service-logins.sql --dry-run=client -o yaml | k apply -f -
k create secret generic cloudswitch-realm --from-file=docker/keycloak/cloudswitch-realm.json --dry-run=client -o yaml | k apply -f -
if ! k get secret cloudswitch-secrets >/dev/null 2>&1; then
  admin=$(openssl rand -hex 24)
  args=()
  setup=("--from-literal=PGPASSWORD=$admin")
  for role in api worker notifications terraform; do
    password=$(openssl rand -hex 24)
    setup+=("--from-literal=$(echo "$role" | tr '[:lower:]' '[:upper:]')_PASSWORD=$password")
    args+=("--from-literal=$role-postgres-connection=Host=postgres;Database=cloudswitch;Username=cloudswitch_${role}_login;Password=$password")
  done
  k create secret generic cloudswitch-db-setup "${setup[@]}"
  k create secret generic cloudswitch-secrets "${args[@]}" \
    --from-literal=postgres-admin-password="$admin" \
    --from-literal=rabbitmq-password="$(openssl rand -hex 24)" \
    --from-literal=keycloak-admin-password="$(openssl rand -hex 24)" \
    --from-literal=admin-postgres-connection="Host=postgres;Database=cloudswitch;Username=cloudswitch;Password=$admin"
fi
k get secret cloudswitch-db-setup >/dev/null
k delete job migrations --ignore-not-found
k apply -f docker/k8s/cloudswitch.yaml
k wait --for=condition=complete job/migrations --timeout=300s
k rollout restart deployment/api deployment/worker deployment/notifications
for app in api worker notifications; do
  k rollout status "deployment/$app" --timeout=300s
done
