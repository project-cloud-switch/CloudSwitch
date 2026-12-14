# Телеметрия и контейнерный deployment

## Метрики и трассировки

Все три сервиса предоставляют анонимные `GET /metrics` в формате Prometheus и `/health/live` с `/health/ready`. В production доступ к telemetry endpoints должен быть ограничен доверенной сетью.

Реализованы:

- HTTP request/error counters и duration sum/count с labels method/route/status.
- Job duration, recovery attempts, probe failures и uncertain cutovers.
- RabbitMQ queue messages и outbox lag.
- `cloudswitch_tasks_pending_total` для pending/running jobs.

Serilog записывает sanitized JSON в stdout с correlation/trace fields; raw exception messages и секреты не выводятся. OpenTelemetry экспортирует traces через OTLP gRPC (`OpenTelemetry:Endpoint`, по умолчанию `http://localhost:4317`) в Jaeger. Пользовательские migration, Doctor и notification activities содержат job/deployment/event correlation, а встроенные ASP.NET Core, HttpClient и Npgsql instrumentation покрывают HTTP и database spans.

## Реальные Terraform и Cloudflare

Development Compose остаётся в deterministic simulation mode. Реальное выполнение запускается только при `Worker:Simulation=false` и одновременной настройке `Terraform:BackendConnection`, HTTPS `Vault:Address` с token и `Cloudflare:Enabled=true`. Worker image содержит pinned Terraform 1.13.5 и использует изолированный PostgreSQL backend workspace для каждого deployment. Npgsql connection преобразуется в PostgreSQL DSN для Terraform, а пароль передаётся процессу только через `PGPASSWORD`. Vault tokens и backend credentials передаются только через deployment secrets и не сохраняются в репозитории. Cloudflare API использует frozen `vault://...#...` credential reference из job; требуются активная авторизованная зона, Zone Read, DNS Edit и чтение/изменение SSL settings. Зона также должна быть выдана owning internal user через `Access:DnsZones`.

Cloudflare настраивается через `Cloudflare:BaseAddress`, `RequestTimeoutSeconds`, `PropagationTimeoutSeconds`, `PollIntervalMilliseconds` и `ProbeTimeoutSeconds`. Для migration поддерживаются TLS modes `full_strict` (Cloudflare `strict`), `full` и `flexible`; записи всегда proxied. Режим `off` отклоняется, поскольку успех требует public HTTPS verification. TTL `1` означает automatic TTL в Cloudflare; остальные значения должны поддерживаться тарифом зоны.

До external write Worker сохраняет prior и desired provider snapshots в `TrafficRouteStates` и отмечает cutover как uncertain. Перед mutation заново читаются и сравниваются zone, TLS setting и record. Внешние изменения, denied access и неоднозначный timeout останавливают выполнение; HTTP mutation никогда не повторяется вслепую. После записи observed snapshot сохраняется отдельно. Timeout или crash требуют reconciliation, а не предположения об успехе или неудаче. Owner-authorized `POST /api/v1/deployments/{id}/traffic-guard/reconcile` требует verified evidence и сохраняет audit сведения о снятии guard.

Public verification ограничена по времени и требует одновременно desired provider record и точную application/revision identity из HTTPS health response. HTTP 200 от старого или чужого приложения успехом не является. Runtime activation и `Succeeded` выполняются только после этой проверки; source infrastructure не удаляется. Provider adapter tests используют только fakes. Реальный cloud cutover и provider smoke test не выполнялись.

## Docker Compose

Compose собирает образы API, Worker и Notifications, один раз применяет миграции и запускает PostgreSQL, RabbitMQ, Keycloak, Jaeger, Prometheus, Elasticsearch, Kibana и Fluent Bit.

```sh
docker compose up -d --wait
```

Адреса:

- API: http://localhost:5080
- Notifications: http://localhost:5081
- Worker: http://localhost:5082
- Jaeger: http://localhost:16686
- Prometheus: http://localhost:9090
- Kibana: http://localhost:5601

Используются отдельные least-privilege service logins. Учётные данные предназначены только для локальной разработки. `docker compose stop` сохраняет named volumes и demo-данные.

Проверка конфигурации и образов:

```sh
docker compose config -q
docker build -f src/CloudSwitch.Api/Dockerfile .
docker build -f src/CloudSwitch.Worker/Dockerfile .
docker build -f src/CloudSwitch.Notifications/Dockerfile .
```

## minikube

Соберите и загрузите images, создайте namespace secret и примените `docker/k8s/cloudswitch.yaml`:

```sh
minikube start
docker build -t cloudswitch-api:latest -f src/CloudSwitch.Api/Dockerfile .
docker build -t cloudswitch-worker:latest -f src/CloudSwitch.Worker/Dockerfile .
docker build -t cloudswitch-notifications:latest -f src/CloudSwitch.Notifications/Dockerfile .
minikube image load cloudswitch-api:latest
minikube image load cloudswitch-worker:latest
minikube image load cloudswitch-notifications:latest
kubectl create namespace cloudswitch
kubectl create secret generic cloudswitch-secrets -n cloudswitch \
  --from-literal=postgres-admin-password=cloudswitch-dev \
  --from-literal=rabbitmq-password=cloudswitch-dev \
  --from-literal=keycloak-admin-password=cloudswitch-dev \
  --from-literal=admin-postgres-connection='Host=postgres;Database=cloudswitch;Username=cloudswitch;Password=cloudswitch-dev' \
  --from-literal=api-postgres-connection='Host=postgres;Database=cloudswitch;Username=cloudswitch_api_login;Password=cloudswitch-api-dev' \
  --from-literal=worker-postgres-connection='Host=postgres;Database=cloudswitch;Username=cloudswitch_worker_login;Password=cloudswitch-worker-dev' \
  --from-literal=notifications-postgres-connection='Host=postgres;Database=cloudswitch;Username=cloudswitch_notifications_login;Password=cloudswitch-notifications-dev' \
  --from-literal=terraform-postgres-connection='Host=postgres;Database=cloudswitch;Username=cloudswitch_terraform_login;Password=cloudswitch-terraform-dev'
kubectl apply -f docker/k8s/cloudswitch.yaml
kubectl wait --for=condition=Available deployment/api deployment/worker deployment/notifications -n cloudswitch --timeout=300s
```

Manifest создаёт StatefulSets для PostgreSQL/RabbitMQ/Elasticsearch, одноразовый migration Job, API/Worker/Notifications, Jaeger, Prometheus и Elasticsearch/Kibana/Fluent Bit. Пароли в manifest не включены. Перед общим deployment замените development credentials и настройте production TLS/proxy.

Проверка client-side schema:

```sh
python3 scripts/verify_kubernetes.py docker/k8s/cloudswitch.yaml
```

Реальный запуск minikube зависит от окружения и не подтверждается только client-side validation.
