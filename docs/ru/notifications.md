# Сервис Notifications

## Текущий объём

`CloudSwitch.Notifications` предоставляет минимальный ASP.NET Core host, проверку Keycloak JWT, сопоставление issuer+subject с внутренним UUID пользователя и авторизованные SignalR-подписки. Сервис не записывает состояние deployments/jobs.

Маршруты:

- `GET /health/live` — анонимная проверка процесса.
- `GET /health/ready` — анонимная проверка PostgreSQL/схемы; 503 при недоступности.
- `GET /metrics` — метрики Prometheus.
- `GET /api/v1/account` — сопоставление аккаунта по JWT.
- `/hubs/updates` — авторизованные SignalR-подписки.

Durable consumers используют независимые очереди `cloudswitch-notifications-job-status-changed` и `cloudswitch-notifications-deployment-health-changed`. Health events доставляются и без миграционного задания.

## Доставка и reconnect

Получение и JSON payload фиксируются до отправки SignalR. Event IDs уникальны, cursors для каждого job/deployment продвигаются строго по sequence. Out-of-order события ждут пропущенную sequence, дубликаты и stale-события пропускаются. Pending events воспроизводятся после restart consumer.

Crash window определено явно: между commit получения и commit cursor повторная отправка SignalR возможна. Доставка браузеру at-least-once, не exactly-once. После reconnect нужно выполнить resync из authoritative reads и дедуплицировать по event ID:

- `GET /api/v1/resync/jobs/{jobId}?afterSequence=0` возвращает события задания владельца после cursor.
- `GET /api/v1/resync/deployments/{deploymentId}` возвращает текущее здоровье и историю инцидентов владельца.

Job updates содержат phase, attempt, correlation, cutover outcome и безопасные ошибки. Health updates содержат provider, incident, sequence, correlation и безопасный reason code.

## Настройка и запуск

Примените общие миграции PostgreSQL и задайте переменные окружения .NET:

- `ConnectionStrings__Postgres`
- `Authentication__Authority`
- `Authentication__Audience` (по умолчанию `cloudswitch-api`)
- `Authentication__RequireHttpsMetadata` (HTTPS обязателен вне Development)

Запуск:

```sh
dotnet run --project src/CloudSwitch.Api -- --migrate
dotnet run --project src/CloudSwitch.Notifications
```

Перед подключением клиентов проверьте `/health/live`, `/health/ready` и `/metrics`.

## JWT и подписки

Проверяются issuer, audience, подпись и срок действия. OIDC `sub` остаётся непрозрачной строкой и сопоставляется через `(iss, sub)` с внутренним UUID. Browser `access_token` принимается только на `/hubs/updates`; остальные маршруты требуют `Authorization: Bearer`.

Группы и методы hub:

- `user:{uuid}` — автоматическая подписка на своего пользователя при connect/reconnect; `SubscribeUser`/`UnsubscribeUser` отклоняют чужие ID.
- `deployment:{uuid}` — `SubscribeDeployment` проверяет владение; `UnsubscribeDeployment` удаляет группу.
- `job:{uuid}` — `SubscribeJob` проверяет владение; `UnsubscribeJob` удаляет группу.

Чужие ID и неавторизованные reconnect отклоняются сервером. До реализации durable consumers доставка событий не обещается.

## Права базы данных

`src/CloudSwitch.Persistence/DatabasePermissions.sql` определяет отдельную NOLOGIN-роль `cloudswitch_notifications`. Её нужно выдать только логину Notifications. Роль сопоставляет пользователей и читает авторизованные ресурсы, но не записывает состояние deployments/jobs. Права на broker inbox/outbox ограничены таблицами сообщений.

## Тесты

```sh
dotnet test tests/CloudSwitch.Notifications.Tests
```

Проверяются валидные/невалидные JWT, два пользователя, чужие resource IDs, reconnect, browser token только для hub, durable ordering, duplicate/out-of-order, crash replay между send/cursor, NotifyOnly, authoritative resync и реальное RabbitMQ consumption с restart.
