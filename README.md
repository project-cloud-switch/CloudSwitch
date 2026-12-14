# CloudSwitch

CloudSwitch is an open-source platform in development for deploying and moving stateless container applications between cloud providers using Terraform.

It aims to monitor application availability and support configurable recovery: notify the owner or recreate the deployment on another provider, verify health, and switch traffic.

## Architecture

| Project | Responsibility |
| --- | --- |
| `CloudSwitch.Api` | Authentication, deployment configuration and job submission. |
| `CloudSwitch.Worker` | Doctor monitors health; Deployer executes provisioning and traffic cutover. |
| `CloudSwitch.Notifications` | Live job updates through SignalR. |
| `CloudSwitch.Contracts` | Shared integration messages. |
| `CloudSwitch.Persistence` | Shared PostgreSQL schema, migrations and durable API/Doctor job creation. |

All three services use ASP.NET Core, PostgreSQL and RabbitMQ with MassTransit.
See the [architecture and event flow](docs/architecture.md).

## Local course demo

Use Docker Compose with the checked-in development fixtures on an isolated local machine.
Run from the root of the repository. Do not start a second copy of the hosts with dotnet run.

```sh
docker compose up -d --build --wait --wait-timeout 240
bash scripts/smoke.sh
python3 scripts/e2e.py
bash scripts/check-logs.sh
docker compose stop
```

Open [API](http://localhost:5080/health/ready), [Notifications](http://localhost:5081/health/ready),
[Worker](http://localhost:5082/health/ready), [Prometheus](http://localhost:9090),
[Jaeger](http://localhost:16686) and [Kibana](http://localhost:5601).
The simulation uses real PostgreSQL, RabbitMQ, Keycloak and SignalR. Terraform and DNS
changes are simulated. The end-to-end test creates a new deployment and job on each run.

For Kubernetes, start a local cluster with `minikube start --memory=6144 --cpus=2`
and run `bash scripts/minikube.sh`. See [the course verification guide](docs/verification.md)
for logging, traces, indexes, tests and deployment details.

## RabbitMQ topology

| Message exchange under CloudSwitch.Contracts.Events | Durable receive queue |
| --- | --- |
| DeploymentRequested | cloudswitch-worker-deployment-requested |
| JobStatusChanged | cloudswitch-notifications-job-status-changed |
| DeploymentHealthChanged | cloudswitch-notifications-deployment-health-changed |

The [wire contracts](docs/contracts.md) define the full exchange names.
Consumers retry after 1, 5 and 10 seconds. MassTransit moves exhausted messages to
the receive queue's `_error` queue. Inspect the event ID, exception and stored job state
before correcting the cause and replaying. Retain the original IDs for deduplication.
Messages without a matching consumer are distinct from handler failures.

## Build and test

Requires a stable .NET 10 SDK.

```sh
dotnet restore CloudSwitch.sln
dotnet build CloudSwitch.sln --no-restore
dotnet test CloudSwitch.sln --no-build
```

Default tests use locally signed tokens and in-memory messaging. Optional PostgreSQL tests use `CLOUDSWITCH_TEST_POSTGRES` and an isolated database; see [verification](docs/api.md#verification-and-remaining-services). No cloud credentials are needed.

[CI checks and exact local commands](docs/ci.md) cover the separate unit/contracts and PostgreSQL/RabbitMQ jobs, including migration consistency and detection of skipped integration tests.

## Development documentation

- [Service contracts](docs/contracts.md)
- [Migration model and development scope](docs/domain-model.md)
- [API setup and authentication](docs/api.md)
- [API v1 implementation decisions](docs/decisions/api-v1.md)
- [Notifications startup and subscriptions](docs/notifications.md)
- [Telemetry and container deployment](docs/telemetry.md)

## License

[MIT](LICENSE)
