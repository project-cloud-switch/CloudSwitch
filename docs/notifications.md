# Notifications service

## Current scope

`CloudSwitch.Notifications` provides the minimal ASP.NET Core host, Keycloak JWT validation, issuer+subject mapping to the internal user UUID and authorized SignalR subscriptions. It does not write deployment/job state.

Implemented routes:

- `GET /health/live` — anonymous process liveness.
- `GET /health/ready` — anonymous PostgreSQL/schema readiness; 503 when the schema is unavailable.
- `GET /metrics` — Prometheus text metrics.
- `GET /api/v1/account` — authenticated internal account mapping.
- `/hubs/updates` — authenticated SignalR subscriptions.

Durable RabbitMQ consumers use independent `cloudswitch-notifications-job-status-changed` and `cloudswitch-notifications-deployment-health-changed` queues. Health events are delivered even without a migration job.

## Delivery and reconnect semantics

A notification receipt and its JSON payload are committed before SignalR send. Delivery IDs are unique, and per-job/per-deployment cursors advance only in sequence order. Out-of-order events wait for missing sequence values; duplicates and stale events are skipped. Pending events are replayed after consumer restart.

The crash window is explicit: after receipt is committed and before the cursor is committed, a crash can cause a repeat SignalR send. Browser delivery is at-least-once, not exactly-once. After reconnect, resynchronize from authoritative reads and deduplicate by event ID:

- `GET /api/v1/resync/jobs/{jobId}?afterSequence=0` returns owned job events after the cursor.
- `GET /api/v1/resync/deployments/{deploymentId}` returns current owned health and incident history.

Job updates include phase, attempt, correlation, cutover outcome and safe error fields. Health updates include provider, incident, sequence, correlation and safe reason code.

## Configuration and startup

Apply shared PostgreSQL migrations, then configure standard .NET environment variables:

- `ConnectionStrings__Postgres`
- `Authentication__Authority`
- `Authentication__Audience` (default `cloudswitch-api`)
- `Authentication__RequireHttpsMetadata` (HTTPS required outside Development)

Run:

```sh
dotnet run --project src/CloudSwitch.Api -- --migrate
dotnet run --project src/CloudSwitch.Notifications
```

Check `/health/live`, `/health/ready` and `/metrics` before connecting clients.

## JWT and subscriptions

The service validates issuer, audience, signature and expiry. OIDC `sub` is treated as an opaque string and mapped through `(iss, sub)` to the existing internal UUID. Browser `access_token` is accepted only on `/hubs/updates`; other routes require the `Authorization: Bearer` header.

Hub groups and methods:

- `user:{uuid}` — automatic own-user subscription at connect/reconnect; `SubscribeUser`/`UnsubscribeUser` reject foreign IDs.
- `deployment:{uuid}` — `SubscribeDeployment` verifies deployment ownership; `UnsubscribeDeployment` removes the group.
- `job:{uuid}` — `SubscribeJob` verifies job ownership; `UnsubscribeJob` removes the group.

Unauthorized IDs and reconnects are rejected server-side. No event delivery is promised until durable consumers are implemented.

## Database permissions

`src/CloudSwitch.Persistence/DatabasePermissions.sql` defines the separate `cloudswitch_notifications` NOLOGIN role. Grant it only to the provisioned Notifications login. It can map users and read authorized resources, but cannot write deployment/job state. Broker inbox/outbox permissions are limited to messaging tables.

## Tests

```sh
dotnet test tests/CloudSwitch.Notifications.Tests
```

Current tests cover valid/invalid JWTs, two users, foreign resource IDs, reconnect, hub-only browser token handling, durable ordering, duplicate/out-of-order messages, send/cursor crash replay, NotifyOnly events, authoritative resync and real RabbitMQ consumption with restart.
