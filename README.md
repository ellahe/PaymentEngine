# PaymentEngine

PaymentEngine is a reference ASP.NET Core service that transfers money between accounts and publishes integration
events through a transactional Outbox and RabbitMQ. It is a focused example of the consistency patterns used in
payment and order systems, not a complete banking ledger.

It demonstrates:

- Atomic balance updates and Outbox writes in a single SQL Server transaction.
- Redis-backed request idempotency for the transfer endpoint.
- Optimistic concurrency using SQL Server `rowversion`.
- At-least-once integration events with publisher confirmations, retries, and terminal dead-letter state.
- Integration tests against real SQL Server, Redis, and RabbitMQ instances.

## Scope and non-goals

- The API does not configure an authentication scheme or authorization policies.
- There are no account-management endpoints. Accounts must be inserted or seeded directly.
- Event delivery is **at-least-once**, not exactly-once. Consumers must be idempotent.
- Consumer queues, bindings, and delivery handlers are outside this repository.

## Architecture

```mermaid
flowchart LR
    Client["Client"] -->|"POST /api/transfers<br/>Idempotency-Key"| Api["PaymentEngine.Api<br/>Idempotency middleware + endpoint"]
    Api -->|"acquire / replay"| Redis[("Redis<br/>idempotency records")]
    Api --> MediatR["MediatR pipeline<br/>TransactionBehavior"]
    MediatR --> Domain["Domain<br/>MoneyTransferService"]
    Domain --> Db[("SQL Server<br/>PaymentAccounts + OutboxMessages")]
    Db --> Worker["OutboxPublisherWorker"]
    Worker -->|"publish + broker confirmation"| Rabbit[("RabbitMQ<br/>payment-engine.events")]
    Rabbit --> Consumers["Consumers<br/>own queues and bindings"]
```

### Projects

| Project | Responsibility |
| --- | --- |
| `src/PaymentEngine.Domain` | `PaymentAccount`, `PaymentAccountId`, `MoneyTransferService`, and domain exceptions. No infrastructure dependencies. |
| `src/PaymentEngine.Application` | Transfer command and handler, MediatR transaction behavior, and abstractions for persistence, Outbox, messaging, and idempotency. |
| `src/PaymentEngine.Infrastructure` | EF Core SQL Server persistence, repository, Outbox writer and worker, RabbitMQ publisher, Redis idempotency store, dependency injection, and validated options. |
| `src/PaymentEngine.Api` | Minimal API endpoint, idempotency middleware, ProblemDetails exception handling, OpenAPI, and host startup. |
| `tests/PaymentEngine.*.Tests` | Domain, application, infrastructure, and API tests. |

### Design decisions

- **Layered dependencies point inward:** `Api -> Application/Infrastructure`, `Infrastructure -> Application/Domain`, and `Application -> Domain`. The domain project has no framework references.
- **Domain invariants stay in the domain:** account balances are mutated only through `PaymentAccount`, and transfer rules live in `MoneyTransferService`.
- **The transaction boundary is explicit:** `TransactionBehavior` wraps commands marked `ITransactionalCommand` and commits the account and Outbox changes together.
- **The Outbox avoids dual writes:** the integration event is persisted in the same transaction as the balance change and published asynchronously.
- **Idempotency fails closed:** if Redis is unavailable or a stored record is invalid, the transfer is rejected with `503` rather than executed without protection.
- **Concurrency uses optimistic locking:** SQL Server `rowversion` prevents lost updates; conflicting writes become `409 Conflict`.
- **Messaging is at-least-once:** publisher confirmations and mandatory publishing improve delivery, but duplicate publication is still possible. Exactly-once delivery is not claimed.
- **Configuration fails fast:** RabbitMQ and Outbox options are validated at startup.

## Technology stack

| Concern | Implementation |
| --- | --- |
| Runtime | .NET 11 (`net11.0`) |
| HTTP | ASP.NET Core Minimal APIs, ProblemDetails, OpenAPI |
| Application pipeline | MediatR 15 |
| Persistence | EF Core 11 with SQL Server |
| Messaging | RabbitMQ.Client 7.3 |
| Idempotency | StackExchange.Redis 3.5 |
| Tests | xUnit 2.9, Testcontainers 4.17, coverlet |
| Solution | `PaymentEngine.slnx` |

## Payment transfer flow

1. The client sends `POST /api/transfers` with an `Idempotency-Key` header.
2. `IdempotencyMiddleware` validates the key, computes a canonical request fingerprint, and acquires the Redis
   record using `SET ... NX PX`.
3. If the key is new, the endpoint maps the request to `TransferMoneyCommand`.
4. `TransactionBehavior` starts a SQL Server transaction.
5. `TransferMoneyCommandHandler` loads both accounts and throws if either is missing.
6. `MoneyTransferService` validates the transfer and mutates the balances. The handler then enqueues a
   `transfer.completed` Outbox message.
7. `TransactionBehavior` saves the tracked account and Outbox changes and commits the transaction.
8. The middleware caches the response in Redis when the status is below `500`, then returns it to the client.
   `OutboxPublisherWorker` publishes the event after the commit.

### Endpoint

```http
POST /api/transfers
Content-Type: application/json
Idempotency-Key: 0f8fad5b-d9cb-469f-a165-70867728950e

{
  "sourceAccountId": "11111111-1111-1111-1111-111111111111",
  "destinationAccountId": "22222222-2222-2222-2222-222222222222",
  "amount": 100.00
}
```

A successful transfer returns `204 No Content`.

```bash
curl -i -X POST http://localhost:5058/api/transfers \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: 0f8fad5b-d9cb-469f-a165-70867728950e" \
  -d '{"sourceAccountId":"11111111-1111-1111-1111-111111111111","destinationAccountId":"22222222-2222-2222-2222-222222222222","amount":100.00}'
```

### Response codes

| Status | Condition |
| --- | --- |
| `204 No Content` | The transfer committed. |
| `400 Bad Request` | Missing or invalid `Idempotency-Key`; non-positive amount; more than two decimal places; same source and destination. |
| `404 Not Found` | Source or destination account does not exist. |
| `409 Conflict` | Insufficient funds; optimistic concurrency conflict; idempotency conflict. |
| `503 Service Unavailable` | Redis is unavailable or the stored idempotency record is invalid. The transfer is not executed. |
| `500 Internal Server Error` | Unexpected failure, such as a destination balance overflow, which has no dedicated error mapping. |

## Idempotency and Redis

Idempotency applies to `POST /api/transfers` and `POST /api/transfers/`.

### Request key and fingerprint

- `Idempotency-Key` is required, must contain exactly one value, and is trimmed.
- The key must be 1-128 characters and must not contain control characters.
- The Redis key is `idempotency:POST:/api/transfers:{idempotencyKey}`.
- The request fingerprint is a SHA-256 hash of canonical JSON containing the source account ID, destination
  account ID, and normalized amount. GUIDs use their canonical `D` form. JSON formatting, field order, and
  differences such as `200` versus `200.0` do not change the fingerprint.

### Redis lifecycle

| Situation | Behavior |
| --- | --- |
| Key does not exist | Acquired with `SET key value NX PX <InProgressTtl>`. The request executes. |
| Same key and same fingerprint, completed | The stored status code, content type, and body are replayed. |
| Same key and same fingerprint, in progress | `409 Conflict` with title `Idempotency conflict`. |
| Same key and different fingerprint | `409 Conflict` with title `Idempotency key conflict`, whether the record is in progress or completed. |
| Redis command fails | `503 Service Unavailable`; the transfer is not executed. |
| Stored record is corrupt or unsupported | `503 Service Unavailable`; the transfer is not executed. |

While a request is being processed, the middleware renews the in-progress lease at `min(TTL / 2, 1 second)` using
an owner token. Completion and renewal are performed with Lua scripts that verify the owner token, so a request
cannot overwrite or release another request's record.

The defaults are:

- `Idempotency:InProgressTtlSeconds`: `60`
- `Idempotency:CompletedTtlSeconds`: `86400` (24 hours)

### Completion and failure behavior

- Any response with a status code below `500` is stored as completed and replayed for the same key and
  fingerprint. This includes `4xx` responses.
- A `5xx` response is **not** cached. The key remains in progress until the in-progress TTL expires. This is a
  deliberate fail-closed choice: the database commit may have happened, so reusing the key immediately could
  execute the transfer twice.
- Completed records expire after the completed TTL. After expiry, the same key is treated as a new request.
- `ConnectionStrings:Redis` is required. The Redis multiplexer is configured with `AbortOnConnectFail = false`,
  so it can reconnect after Redis becomes available again. Transfer requests still fail with `503` while Redis is
  unavailable.

Idempotency is bounded by the configured TTLs and by the stored response. It is not a distributed exactly-once
guarantee.

## Transactional Outbox lifecycle

The Outbox makes the database change and the integration event atomic. It does not make broker delivery exactly
once.

1. `OutboxWriter.Enqueue` requires an active database transaction. It adds an `OutboxMessages` row but does not
   call `SaveChanges`.
2. `TransactionBehavior` calls `SaveChanges` and commits the account updates and the Outbox row in the same
   SQL Server transaction.
3. `OutboxPublisherWorker` polls for pending rows. It claims a batch inside a transaction using
   `UPDLOCK, READPAST, ROWLOCK`, assigns a `LockId`, and sets `LockedUntilUtc = now + LeaseSeconds`.
4. The worker publishes each claimed message through `IIntegrationEventPublisher`.
5. On success, it sets `ProcessedOnUtc`, clears the lock, and clears `LastError`, but only if it still owns the
   lease.
6. On failure, it increments `AttemptCount`, stores up to 4000 characters of `LastError`, sets `NextAttemptUtc`
   with exponential backoff, and clears the lock.
7. When the next attempt count reaches `Outbox:MaxAttempts`, the row is marked with `DeadLetteredOnUtc` and is no
   longer retried.

Pending rows are selected only when:

```text
ProcessedOnUtc IS NULL
AND DeadLetteredOnUtc IS NULL
AND NextAttemptUtc <= now
AND (LockedUntilUtc IS NULL OR LockedUntilUtc < now)
```

The retry delay is:

```text
min(MaxRetryDelaySeconds, BaseRetryDelaySeconds * 2^AttemptCount)
```

with the exponent capped at 20.

### Delivery guarantees

- A successful RabbitMQ publish is acknowledged by the broker, but the Outbox row may still fail to be marked as
  processed. If the lease expires, the message can be published again.
- Messages can therefore be delivered more than once. Consumers must be idempotent.
- Dead-lettering is terminal **Outbox state** (`DeadLetteredOnUtc`). This application does not declare a RabbitMQ
  dead-letter exchange, retry queue, or consumer queue.
- The worker orders each claimed batch by `OccurredOnUtc` and `Id`. Global ordering across batches or multiple
  workers is not guaranteed.

The Outbox schema is defined in
`src/PaymentEngine.Infrastructure/Persistence/Configurations/OutboxMessageConfiguration.cs`; the pending index is
`IX_OutboxMessages_Pending` on `(NextAttemptUtc, OccurredOnUtc)` filtered to non-processed, non-dead-lettered rows.

## RabbitMQ publishing

`RabbitMqIntegrationEventPublisher` publishes to a durable topic exchange.

| Setting | Value |
| --- | --- |
| Exchange | `payment-engine.events` |
| Exchange type | `topic` |
| Routing key | Event type, for example `transfer.completed` |
| Delivery mode | `persistent` |
| Publisher confirmations | Enabled, with confirmation tracking |
| Mandatory publishing | Enabled |
| Content type | `application/json` |
| Content encoding | `utf-8` |

Message properties include the Outbox row ID as `MessageId`, the event type as `Type`, the current Unix timestamp,
and the persistent delivery mode.

The publisher owns a lazily created connection and channel. Publishes are serialized through a semaphore because
RabbitMQ.Client channels do not support concurrent operations. On publish failure the channel is reset; if the
connection is closed it is recreated on the next attempt. Automatic recovery and topology recovery are enabled,
with a five-second network recovery interval.

The application does not declare consumer queues or bindings. Each consumer owns its queue and binds it to the
shared exchange using the event types it handles. There are no application-level RabbitMQ retries or dead-letter
exchanges; retries and terminal failure are managed by the Outbox worker.

## Concurrency and monetary precision

- `PaymentAccounts.Balance` is stored as `decimal(18,2)`.
- Each account has a SQL Server `rowversion` concurrency token. EF Core includes the original value in updates.
- If another transaction updates the same account first, the stale `SaveChanges` raises
  `DbUpdateConcurrencyException`. The transaction is rolled back and the API returns `409 Conflict` with title
  `Concurrency conflict`.
- Concurrency conflicts are not retried automatically. A new attempt should use a new idempotency key, because the
  original attempt's `409` response is cached under the original key.

`MoneyTransferService` enforces these transfer rules before mutating balances:

- Source and destination must be different accounts.
- The amount must be greater than zero.
- The amount must have at most two decimal places.
- The source balance must be sufficient.
- The destination balance must not overflow the domain's decimal range.

The two-decimal rule is required because balances are persisted as `decimal(18,2)`. Without it, SQL Server would
round the debit and credit independently and a fractional amount such as `10.005` could create or destroy money.

## Run locally

### Prerequisites

- .NET 11 SDK.
- Docker Desktop or another Docker daemon for Redis, RabbitMQ, and container-based tests.
- A SQL Server instance. Docker Compose in this repository starts Redis and RabbitMQ only; it does **not** start
  SQL Server.

### 1. Start Redis and RabbitMQ

```bash
docker compose up -d
```

| Service | Endpoint | Credentials |
| --- | --- | --- |
| Redis | `localhost:6379` | none |
| RabbitMQ AMQP | `localhost:5672` | `paymentengine` / `paymentengine` |
| RabbitMQ management UI | <http://localhost:15672> | `paymentengine` / `paymentengine` |

The compose file uses named volumes for Redis and RabbitMQ data. Use `docker compose down` to stop the services;
add `-v` to remove the volumes.

The RabbitMQ `guest` user is restricted by RabbitMQ to loopback connections, so the compose service creates a
dedicated development user. These credentials are for local development only.

### 2. Configure SQL Server and Redis

`appsettings.Development.json` contains these local defaults:

```text
Server=localhost;Database=PaymentEngine;Integrated Security=True;TrustServerCertificate=True;
localhost:6379
```

Override them for your environment, for example:

```text
ConnectionStrings__PaymentEngine=Server=sql.internal;Database=PaymentEngine;User Id=...;Password=...;TrustServerCertificate=True;
ConnectionStrings__Redis=redis.internal:6379
```

### 3. Apply database migrations

The API does not migrate the database automatically at startup. Apply the migrations before running it:

```bash
dotnet ef database update \
  --project src/PaymentEngine.Infrastructure \
  --startup-project src/PaymentEngine.Api
```

If the EF CLI is not installed:

```bash
dotnet tool install --global dotnet-ef
```

For local development, ensure `ASPNETCORE_ENVIRONMENT=Development` or provide
`ConnectionStrings:PaymentEngine` through an environment variable so the design-time host can resolve the
connection string.

### 4. Run the API

```bash
dotnet build PaymentEngine.slnx -c Debug
dotnet run --project src/PaymentEngine.Api --launch-profile http
```

The HTTP profile listens on <http://localhost:5058>. In Development, the OpenAPI document is available at
<http://localhost:5058/openapi/v1.json>.

The API has no account-creation endpoint. Insert accounts into `PaymentAccounts` directly (or use the test
fixtures) before calling the transfer endpoint.

## Configuration reference

| Key | Default | Notes |
| --- | --- | --- |
| `ConnectionStrings:PaymentEngine` | Development: local SQL Server | Required at runtime. |
| `ConnectionStrings:Redis` | Development: `localhost:6379` | Required; the application throws if missing. |
| `Idempotency:InProgressTtlSeconds` | `60` | Values `<= 0` fall back to `60`. |
| `Idempotency:CompletedTtlSeconds` | `86400` | Values `<= 0` fall back to `86400`. |
| `Outbox:BatchSize` | `20` | Must be positive. |
| `Outbox:PollIntervalSeconds` | `2` | Must be positive. |
| `Outbox:LeaseSeconds` | `60` | Must be positive and greater than `PollIntervalSeconds`. |
| `Outbox:MaxAttempts` | `10` | Must be positive. |
| `Outbox:BaseRetryDelaySeconds` | `2` | Must be positive. |
| `Outbox:MaxRetryDelaySeconds` | `300` | Must be greater than or equal to `BaseRetryDelaySeconds`. |
| `RabbitMq:Host` | `localhost` | Required. |
| `RabbitMq:Port` | `5672` | Must be between 1 and 65535. |
| `RabbitMq:UserName` | `guest` | Required. Development uses `paymentengine`. |
| `RabbitMq:Password` | `guest` | Required. Development uses `paymentengine`. |
| `RabbitMq:VirtualHost` | `/` | Required. |
| `RabbitMq:Exchange` | `payment-engine.events` | Required. |
| `RabbitMq:RequestedHeartbeatSeconds` | `30` | Must be between 1 and 600. |
| `RabbitMq:RequestedConnectionTimeoutSeconds` | `10` | Must be between 1 and 300. |

Use double underscores for nested environment variables, for example `RabbitMq__Host` or
`ConnectionStrings__Redis`. The `Outbox` and `RabbitMq` sections are validated at startup.

## Database migrations

Migrations live in `src/PaymentEngine.Infrastructure/Persistence/Migrations`:

- `20261205163356_InitialCreate` creates `PaymentAccounts`.
- `20261208154815_AddOutboxMessages` creates `OutboxMessages` and its filtered pending index.

`PaymentAccounts` contains:

- `Id uniqueidentifier` primary key.
- `Balance decimal(18,2)`.
- `RowVersion rowversion` for optimistic concurrency.

`OutboxMessages` contains the event type, JSON payload, timestamps, retry and dead-letter state, optional lock
fields, and optional `AggregateId`/`CorrelationId` columns.

Add a migration with:

```bash
dotnet ef migrations add <MigrationName> \
  --project src/PaymentEngine.Infrastructure \
  --startup-project src/PaymentEngine.Api \
  --output-dir Persistence/Migrations
```

## Tests

| Project | Coverage | External dependency |
| --- | --- | --- |
| `tests/PaymentEngine.Domain.Tests` | Account and transfer rules, precision, domain exceptions. | None. |
| `tests/PaymentEngine.Application.Tests` | Command handler and transaction behavior. | None; uses fakes. |
| `tests/PaymentEngine.Infrastructure.Tests` | EF persistence, migrations, unit of work, Outbox, Redis store, RabbitMQ publisher, and real SQL Server + RabbitMQ end-to-end flow. | Local SQL Server and Docker containers. |
| `tests/PaymentEngine.Api.Tests` | HTTP contract, idempotency, concurrency mapping, and amount precision. | Local SQL Server. Redis and RabbitMQ are replaced with test doubles. |

Build and run the test projects:

```bash
dotnet build PaymentEngine.slnx -c Debug

dotnet test tests/PaymentEngine.Domain.Tests/PaymentEngine.Domain.Tests.csproj -c Debug
dotnet test tests/PaymentEngine.Application.Tests/PaymentEngine.Application.Tests.csproj -c Debug
dotnet test tests/PaymentEngine.Api.Tests/PaymentEngine.Api.Tests.csproj -c Debug
```

`PaymentEngine.Application.Tests` is not included in `PaymentEngine.slnx`; run it explicitly as shown above.

### Infrastructure tests

The infrastructure suite uses the local SQL Server instance for persistence tests and Testcontainers for Redis,
RabbitMQ, and the end-to-end Outbox test (which runs against a SQL Server container).

```bash
# Windows PowerShell
$env:TESTCONTAINERS_RYUK_DISABLED = "true"
dotnet test tests/PaymentEngine.Infrastructure.Tests/PaymentEngine.Infrastructure.Tests.csproj -c Debug
```

```bash
# Bash
export TESTCONTAINERS_RYUK_DISABLED=true
dotnet test tests/PaymentEngine.Infrastructure.Tests/PaymentEngine.Infrastructure.Tests.csproj -c Debug
```

Containers used by the suite:

- `redis:7-alpine`
- `rabbitmq:4-management`
- `mcr.microsoft.com/mssql/server:2022-latest`

The local SQL Server persistence tests expect `localhost` with integrated security and use the database
`PaymentEngine_IntegrationTests`. The API tests create unique databases named
`PaymentEngine_Api_IntegrationTests_<id>` and drop them on disposal.

Run only the tests that do not use Testcontainers:

```bash
dotnet test tests/PaymentEngine.Infrastructure.Tests/PaymentEngine.Infrastructure.Tests.csproj -c Debug \
  --filter "FullyQualifiedName!~RedisIdempotencyStoreTests&FullyQualifiedName!~RabbitMqIntegrationEventPublisherIntegrationTests&FullyQualifiedName!~OutboxPublishingEndToEndTests"
```

This filtered run still requires the local SQL Server instance. If your environment restricts the registry that
Testcontainers uses for its Ryuk helper, pre-pull the images above and set `TESTCONTAINERS_RYUK_DISABLED=true`.
The fixtures still dispose their containers.

The last full local run passed 121 tests: 28 Domain, 12 Application, 55 Infrastructure, and 26 API.

## Guarantees and limitations

- **At-least-once, not exactly-once:** a published message can be published again if the process stops before the
  Outbox row is marked processed. Consumers must be idempotent.
- **Idempotency is TTL-bounded:** completed records expire, and a `5xx` leaves a key in progress until the
  in-progress TTL expires. After expiry, a retry can execute again.
- **Fail closed:** Redis outages or corrupt idempotency records reject the transfer with `503` instead of
  executing it unprotected.
- **No automatic concurrency retry:** a `rowversion` conflict returns `409`; retry with a new idempotency key.
- **No authentication or account-management API:** this repository focuses on the transfer and messaging path.
- **Externalized state:** SQL Server, Redis, and RabbitMQ hold all coordination state. The Outbox claim uses update
  locks and a lease so workers do not intentionally claim the same row.
