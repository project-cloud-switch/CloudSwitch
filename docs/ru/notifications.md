# Сервис Notifications

## Текущий объём

`CloudSwitch.Notifications` предоставляет минимальный ASP.NET Core host, проверку Keycloak JWT, сопоставление issuer+subject с внутренним UUID пользователя и авторизованные SignalR-подписки. Сервис не записывает состояние deployments/jobs.

Маршруты:

- `GET /health/live` — анонимная проверка процесса.
- `GET /health/ready` — анонимная проверка PostgreSQL/схемы; 503 при недоступности.
- `GET /metrics` — метрики Prometheus.
- `GET /api/v1/account` — сопоставление аккаунта по JWT.
- `/hubs/updates` — авторизованные SignalR-подписки.

Durable consumers RabbitMQ, дедупликация, доставка браузеру и resync после reconnect реализуются следующими этапами и здесь не заявляются.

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

Проверяются валидные/невалидные JWT, два пользователя, чужие resource IDs, reconnect и browser token только для hub. Проверки RabbitMQ consumption и durable ordering добавляются вместе с consumers.
