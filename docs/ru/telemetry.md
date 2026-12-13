# Телеметрия и контейнерный deployment

## Метрики и трассировки

Все три сервиса предоставляют анонимные `GET /metrics` в формате Prometheus и `/health/live` с `/health/ready`. В production доступ к telemetry endpoints должен быть ограничен доверенной сетью.

Реализованы:

- HTTP request/error counters и duration sum/count с labels method/route/status.
- Job duration, recovery attempts, probe failures и uncertain cutovers.
- RabbitMQ queue messages и outbox lag.
- `cloudswitch_tasks_pending_total` для pending/running jobs.

Serilog записывает sanitized JSON в stdout с correlation/trace fields; raw exception messages и секреты не выводятся. OpenTelemetry экспортирует traces через OTLP gRPC (`OpenTelemetry:Endpoint`, по умолчанию `http://localhost:4317`) в Jaeger. Пользовательские migration, Doctor и notification activities содержат job/deployment/event correlation, а встроенные ASP.NET Core, HttpClient и Npgsql instrumentation покрывают HTTP и database spans.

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
  --from-literal=notifications-postgres-connection='Host=postgres;Database=cloudswitch;Username=cloudswitch_notifications_login;Password=cloudswitch-notifications-dev'
kubectl apply -f docker/k8s/cloudswitch.yaml
kubectl wait --for=condition=Available deployment/api deployment/worker deployment/notifications -n cloudswitch --timeout=300s
```

Manifest создаёт StatefulSets для PostgreSQL/RabbitMQ/Elasticsearch, одноразовый migration Job, API/Worker/Notifications, Jaeger, Prometheus и Elasticsearch/Kibana/Fluent Bit. Пароли в manifest не включены. Перед общим deployment замените development credentials и настройте production TLS/proxy.

Проверка client-side schema:

```sh
python3 scripts/verify_kubernetes.py docker/k8s/cloudswitch.yaml
```

Реальный запуск minikube зависит от окружения и не подтверждается только client-side validation.
