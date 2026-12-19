# Task Management Service

A task management backend service plus an event listener service.
Stack: .NET 8, ASP.NET Core Web API, EF Core + PostgreSQL, RabbitMQ, OpenTelemetry, Docker Compose.

The original assignment is in [Task.md](Task.md) (Russian).
Full manual end-to-end test cases are in [TEST_CASES.md](TEST_CASES.md).

---

## Quick start

Only Docker Desktop is required. All commands are run from the repository root:

    docker compose up --build -d

Wait until everything is `Healthy` (takes ~30 seconds on the first build):

    docker compose ps

| What | URL |
|---|---|
| Tasks API | http://localhost:8080/api/tasks |
| API healthcheck (DB + everything else) | http://localhost:8080/health |
| Listener healthcheck (checks RabbitMQ) | http://localhost:8081/health |
| Events accumulated by the listener | http://localhost:8081/api/task-events |
| RabbitMQ Management UI | http://localhost:15672 (guest / guest) |

---

## Basic usage (a few commands to poke at it)

Each command is shown per platform. PowerShell works out of the box on Windows,
macOS and Linux; curl is preinstalled on macOS and Linux.

### Create a task

Windows (PowerShell):

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Buy milk","description":"Test case 1"}'
    $t

macOS / Linux (bash, zsh):

    t=$(curl -s -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" \
      -d '{"title":"Buy milk","description":"Test case 1"}')
    echo "$t"

### List all tasks

Windows (PowerShell):

    Invoke-RestMethod http://localhost:8080/api/tasks

macOS / Linux:

    curl -s http://localhost:8080/api/tasks

### Get a single task

Windows (PowerShell):

    Invoke-RestMethod "http://localhost:8080/api/tasks/$($t.id)"

macOS / Linux (extracting the id with jq; any JSON parser works):

    id=$(echo "$t" | jq -r .id)
    curl -s "http://localhost:8080/api/tasks/$id"

### Update a task (partial: only send the fields you want to change)

Windows (PowerShell):

    Invoke-RestMethod -Method Put "http://localhost:8080/api/tasks/$($t.id)" `
      -ContentType "application/json" -Body '{"status":1}'

macOS / Linux:

    curl -s -X PUT "http://localhost:8080/api/tasks/$id" \
      -H "Content-Type: application/json" \
      -d '{"status":1}'

Statuses: `0 = New`, `1 = InProgress`, `2 = Done`.

### Delete a task

Windows (PowerShell):

    Invoke-RestMethod -Method Delete "http://localhost:8080/api/tasks/$($t.id)"

macOS / Linux (prints the status code):

    curl -s -o /dev/null -w "%{http_code}\n" -X DELETE "http://localhost:8080/api/tasks/$id"

### Look at the events the listener received

Windows (PowerShell):

    Invoke-RestMethod http://localhost:8081/api/task-events

macOS / Linux:

    curl -s http://localhost:8081/api/task-events

Every task change reaches the listener twice: once through the synchronous HTTP channel,
once through RabbitMQ (see the "Reliability" section below).

### Full test cases

For the complete set of end-to-end verification scenarios (validation, failure of RabbitMQ,
listener degradation, guaranteed delivery) see [TEST_CASES.md](TEST_CASES.md).
All cases are also automated in `TaskManagement.Tests.Integration` (see "Integration tests" below).

---

## Tests

Unit tests (no external dependencies — no Docker/PostgreSQL/RabbitMQ needed):

    dotnet test

Unit tests also run automatically in CI on every push and pull request
(see `.github/workflows/ci.yml`).

Run a single test group:

    dotnet test --filter "FullyQualifiedName~OutboxDispatcherTests"
    dotnet test --filter "FullyQualifiedName~EventStoreTests"

### Covered areas

| Test file | What it verifies | Cases |
|---|---|---|
| `TaskServiceTests` | CRUD, partial updates, RabbitMQ/listener failures don't break the operation, event stays in the outbox, slow listener doesn't delay the response | 10 |
| `OutboxDispatcherTests` | delivery and marking, return to the queue on publish failure, broken payload doesn't block the loop, empty queue | 4 |
| `EventSerializationTests` | lossless round-trip of the event payload (all event types and statuses) | 5 |
| `EventStoreTests` | 1000-event limit with eviction of old ones, chronological order, working from 4 threads | 4 |
| `ContractValidationTests` | `[Required]`/`[StringLength]` present on contracts, nullable status for partial update, `TaskResponse` mapping | 8 |

## Integration tests (automated end-to-end)

`TaskManagement.Tests.Integration` contains real xUnit integration tests covering
all test cases from TEST_CASES.md (TC-1..TC-8). A shared fixture builds and starts the
whole stack via docker compose (PostgreSQL + RabbitMQ + listener + API), waits for
healthchecks, runs the tests against the live services and tears everything down
afterwards. The reliability tests actually kill the RabbitMQ broker and the listener
container mid-run and verify recovery.

Run it locally (requires Docker):

    dotnet test TaskManagement.Tests.Integration

The suite runs as the `integration-tests` job in CI (`.github/workflows/ci.yml`)
after the unit tests pass on every push and pull request.

TEST_CASES.md still documents the same scenarios as manual commands
(PowerShell and macOS/Linux variants) for interactive exploration.

### Cleanup

    docker compose down -v     # remove containers and database data

---

## Architecture

- **TaskManagement.Domain** — pure entities: `TaskItem`, `OutboxMessage`, `TaskChangedEvent`. Depends on nothing.
- **TaskManagement.Application** — repository interfaces, `TaskService` business logic, background `OutboxDispatcher` (guaranteed delivery), background best-effort sync notifications. Depends only on Domain + DI/Logging abstractions.
- **TaskManagement.Infrastructure** — implementations: EF Core (`EfTaskRepository`, `EfOutboxRepository` with `FOR UPDATE SKIP LOCKED`), reliable `RabbitMqPublisher`, HTTP client `SyncEventClient`, EF migrations.
- **TaskManagement.Api** — controllers, DataAnnotations validation, global exception handler (ProblemDetails), healthchecks, OpenTelemetry.
- **TaskEventsListener** — a separate service: REST endpoint for synchronous notifications + RabbitMQ consumer (manual ack, auto-reconnect), bounded in-memory EventStore (max 1000 events).
- **TaskManagement.Tests** — 31 unit tests with no external dependencies: `TaskService` (CRUD, partial updates, delivery failure scenarios), `OutboxDispatcher` (guaranteed delivery and retries), event payload serialization, the listener's `EventStore` (memory bound and thread safety), API contracts (validation attributes and DTO mapping).
- **TaskManagement.Tests.Integration** — 8 end-to-end tests (TC-1..TC-8) running against a real docker compose stack managed by a shared xUnit fixture; includes failure-injection tests that stop RabbitMQ / the listener and verify recovery.

## Reliability (production-grade decisions)

1. **Transactional Outbox.** Every event is written to the `OutboxMessages` table in the same
   transaction as the task change. The commit is either atomic together with the event, or doesn't happen at all.
2. **Guaranteed delivery (at-least-once).** The background `OutboxDispatcher` every 5 seconds
   atomically dequeues undelivered messages (`UPDATE ... FOR UPDATE SKIP LOCKED` — no races
   and no duplicates between instances) and publishes them to RabbitMQ with **publisher confirms**.
3. **No duplicates when the broker is healthy.** Fast publication happens immediately; the outbox
   row is marked delivered in the same transaction — the dispatcher will never see it. If the
   fast publish fails, the row goes back to the queue and is retried.
4. **Resilient RabbitMQ client.** Lazy reconnect after a disconnect (the service doesn't die at
   startup and doesn't stop working forever), 30s heartbeat, confirm on every publish.
5. **Consumer with manual ack.** A message is acknowledged only after successful processing;
   on failure — nack + requeue. The consumer loop automatically reconnects to the broker.
6. **The sync channel doesn't block the user response.** The notification to the listener is sent
   in the background: with the listener down the API responds in milliseconds instead of waiting
   through all retries until the timeout (`StandardResilienceHandler`, exponential backoff,
   10s HttpClient timeout). Background notifications are drained on graceful shutdown.
7. **Delivery failure doesn't affect the business operation.** If RabbitMQ or the listener is
   unavailable, the user request still completes successfully — the event just waits its turn in the outbox.
8. **EF migrations instead of EnsureCreated.** The DB schema is versioned (`Database.Migrate()` at startup).
9. **Healthchecks** at `/health`: the API checks PostgreSQL availability, the listener — RabbitMQ state.
10. **Observability**: structured logging in both services, OpenTelemetry traces with service names.

### How this is verified

| Item | Unit tests | Integration tests (TaskManagement.Tests.Integration) |
|---|---|---|
| 1. Transactional outbox | `TaskServiceTests` | TC-7 |
| 2. Guaranteed delivery (at-least-once) | `OutboxDispatcherTests` | TC-7, TC-8 |
| 3. No duplicates with a healthy broker | `OutboxDispatcherTests` | TC-5 |
| 4. Resilient RabbitMQ client | — | TC-7 |
| 5. Consumer with manual ack / reconnect | — | TC-7, TC-8 |
| 6. Sync channel doesn't block the response | `TaskServiceTests` | TC-8 |
| 7. Delivery failure doesn't affect the operation | `TaskServiceTests` | TC-7, TC-8 |
| 8. EF migrations | — | TC-1 (startup with a clean DB) |
| 9. Healthchecks | — | all TCs |
| 10. Observability | — | container logs |

Items marked "—" in the unit-test column cannot be verified without a real
PostgreSQL/RabbitMQ (would require Testcontainers): there, the actual behavior of
`FOR UPDATE SKIP LOCKED` under contention, publisher confirms and manual ack is verified.
They are confirmed by the integration tests Tc7 and Tc8, which run against real
docker compose services both locally and in CI.

## Run locally without Docker

1. Start PostgreSQL and RabbitMQ any way you like (or `docker compose up -d postgres rabbitmq`).
2. `dotnet run --project TaskEventsListener`
3. `dotnet run --project TaskManagement.Api` (migrations are applied automatically)

All commands from "Basic usage" and the test cases in TEST_CASES.md can be run against the
locally running services. Unit tests: `dotnet test`.