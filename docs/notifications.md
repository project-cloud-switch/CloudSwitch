# Notifications service

## Current scope

`CloudSwitch.Notifications` provides the minimal ASP.NET Core host, Keycloak JWT validation, issuer+subject mapping to the internal user UUID and authorized SignalR subscriptions. It does not write deployment/job state.

Implemented routes:

- `GET /health/live` — anonymous process liveness.
- `GET /health/ready` — anonymous PostgreSQL/schema readiness; 503 when the schema is unavailable.
- `GET /metrics` — Prometheus text metrics.
- `GET /api/v1/account` — authenticated internal account mapping.
- `/hubs/updates` — authenticated SignalR subscriptions.

Durable RabbitMQ consumers, event deduplication, browser event delivery and reconnect resynchronization are subsequent stages and are not claimed here.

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

Current tests cover valid/invalid JWTs, two users, foreign resource IDs, reconnect and hub-only browser token handling. RabbitMQ consumption and durable ordering tests are added with the consumer stage.
