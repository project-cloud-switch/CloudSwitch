# Telemetry and container deployment

## Metrics and tracing

All three services expose anonymous `GET /metrics` in Prometheus text format and `/health/live` plus `/health/ready`. Restrict telemetry endpoints to the trusted network in production.

Implemented metrics include:

- HTTP request/error counters and duration sum/count with method/route/status labels.
- Job duration, recovery attempts, probe failures and uncertain cutovers.
- RabbitMQ queue messages and outbox lag.
- `cloudswitch_tasks_pending_total` for pending/running jobs.

Serilog writes sanitized JSON to stdout with correlation and trace fields; raw exception messages and secrets are not emitted. OpenTelemetry exports traces through OTLP gRPC (`OpenTelemetry:Endpoint`, default `http://localhost:4317`) to Jaeger. Custom migration, Doctor and notification activities carry job/deployment/event correlation, while built-in ASP.NET Core, HttpClient and Npgsql instrumentation covers HTTP and database spans.

## Real Terraform and Cloudflare execution

Development Compose remains in deterministic simulation mode. Real execution starts only when `Worker:Simulation=false` and all of the following are configured: `Terraform:BackendConnection`, HTTPS `Vault:Address` with a token, and `Cloudflare:Enabled=true`. The Worker image contains pinned Terraform 1.13.5 and uses an isolated per-deployment PostgreSQL backend workspace. The Npgsql backend connection is converted to Terraform's PostgreSQL DSN; its password is passed only as `PGPASSWORD` to the Terraform process. Vault tokens and backend credentials must come from deployment secrets, never from checked-in configuration. Cloudflare API access uses the frozen job's `vault://...#...` credential reference and requires an active authorized zone, Zone Read, DNS Edit and SSL settings read/write permissions. DNS zone grants must also be assigned to the owning internal user through `Access:DnsZones`.

Cloudflare settings are available through `Cloudflare:BaseAddress`, `RequestTimeoutSeconds`, `PropagationTimeoutSeconds`, `PollIntervalMilliseconds` and `ProbeTimeoutSeconds`. Supported migration TLS modes are `full_strict` (Cloudflare `strict`), `full` and `flexible`; records are proxied. `off` is rejected because a successful migration requires public HTTPS verification. TTL `1` has Cloudflare's automatic-TTL meaning; other values must be accepted by the zone's Cloudflare plan.

Before any external write, Worker persists the prior and desired provider snapshots in `TrafficRouteStates` and marks job cutover uncertain. It re-reads and compares the zone, TLS setting and record before mutation. External edits, denied access and ambiguous timeouts stop execution; no HTTP mutation is retried blindly. After the write, the observed snapshot is persisted separately. A timeout or crash requires reconciliation rather than assuming failure or success. The owner-authorized `POST /api/v1/deployments/{id}/traffic-guard/reconcile` endpoint requires verified evidence and audits who cleared the guard.

Public verification is bounded and requires both the desired provider record and the exact target application/revision identity from the HTTPS health response. HTTP 200 from an old or unrelated application is not success. Runtime activation and `Succeeded` occur only after this verification; source infrastructure is not deleted. The provider adapter tests use fakes only. No real-cloud cutover or provider smoke test has been performed.

## Docker Compose

The Compose file builds API, Worker and Notifications images, applies migrations once and starts PostgreSQL, RabbitMQ, Keycloak, Jaeger, Prometheus, Elasticsearch, Kibana and Fluent Bit.

```sh
docker compose up -d --wait
```

Endpoints:

- API: http://localhost:5080
- Notifications: http://localhost:5081
- Worker: http://localhost:5082
- Jaeger: http://localhost:16686
- Prometheus: http://localhost:9090
- Kibana: http://localhost:5601

Compose uses separate least-privilege service logins. Development credentials are fixtures only. `docker compose stop` preserves all named volumes and demo data.

Validate configuration and images:

```sh
docker compose config -q
docker build -f src/CloudSwitch.Api/Dockerfile .
docker build -f src/CloudSwitch.Worker/Dockerfile .
docker build -f src/CloudSwitch.Notifications/Dockerfile .
```

## minikube

Run `minikube start --memory=6144 --cpus=2` and `bash scripts/minikube.sh`.
Use a fresh minikube profile for the first install. This script targets the minikube context,
loads local images, creates database and broker credentials once, imports the development
realm, runs migrations before role grants, then waits for all three rollouts. Preserve both
database Secrets when reusing the database volume. The development realm is a local fixture.

```sh
kubectl --context=minikube -n cloudswitch get pods,svc,jobs
kubectl --context=minikube -n cloudswitch port-forward svc/notifications 5081:80
```

See [verification](verification.md) for telemetry checks and the separate Yandex Cloud configuration.
