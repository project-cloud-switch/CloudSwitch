# Course verification

## Test evidence

CI runs on pull requests and pushes to main. It builds Release, checks .NET analyzers,
runs the unit and contract suites with Coverlet, runs integration suites against isolated
PostgreSQL and RabbitMQ, builds images, and tests clean Compose and Minikube installations.
See the job summaries and `unit-results` artifact for line counts and Cobertura XML.

```sh
dotnet test CloudSwitch.sln -c Release --filter 'Category!=ExternalIntegration' --collect:"XPlat Code Coverage" --results-directory TestResults/unit
python3 scripts/coverage_gate.py TestResults/unit
```

Use a fresh results directory for each run. The gate unions source file and line pairs across
test assemblies. It excludes generated migrations and counts domain, services, orchestration,
delivery, subscriptions and validation directories. More than 60% of these lines must run.
The separate overall figure includes infrastructure. External integration tests do not inflate
the unit result.

## Data and messaging

PostgreSQL users are keyed by identity issuer and subject. A deployment has target configurations,
runtime, health and incident history. The job row stores status, attempt, update time, lease expiry
and fencing token. Conditional writes prevent stale workers from publishing progress. The transactional
outbox commits work with state changes. Consumers use stable identifiers on redelivery.

| Query | Index purpose |
| --- | --- |
| Resolve account by issuer and subject | Unique external identity prevents duplicate accounts |
| Submit migration or replay a request | Active job uniqueness and manual idempotency key protect concurrent submissions |
| Recover an expired worker lease | Job status and expiry narrow the recovery scan |
| Resync job events after sequence N | Job ID and sequence support ordered range reads |
| Drain waiting notifications | Kind, aggregate ID, state and sequence select the next pending event |

## Trace a simulated migration

Run the README demo. The end-to-end client signs in through Keycloak, starts an authenticated
SignalR long-polling connection, registers a deployment and target, submits a job twice with one
idempotency key and checks for a successful notification. Use the job ID and event correlation ID
to follow the API submission, PostgreSQL outbox, RabbitMQ consumer, Worker checkpoints and
notification fan-out. The SignalR payload carries a W3C trace parent. Search Jaeger by the printed
trace ID to inspect DeploymentRequested.Publish → Worker.Migration → PostgreSQL and the
SignalR.notification span. The smoke test checks all three service names, the Worker database
call and the application spans in a single trace, then reports its ID in the CI log.

## Operations

In Prometheus, query `up{job="cloudswitch"}`, `cloudswitch_tasks_pending_total`,
`cloudswitch_queue_messages` and `cloudswitch_job_duration_milliseconds_count`.
Serilog writes JSON with levels, trace IDs and correlation fields. Fluent Bit forwards container
logs to Elasticsearch. In Kibana create a data view named `cloudswitch-logs*` and search for
a trace ID. The Compose collector expects Docker's json-file driver on a Linux daemon.

The full local stack includes Elasticsearch, Kibana and Fluent Bit. The small Yandex VM uses
Prometheus and memory-bounded Jaeger with internal-only access. The dashboard proxies only
its documented operations. Use local Compose or a Kubernetes port-forward for the authenticated
SignalR hub. Production provider execution requires separate credentials and explicit configuration.
