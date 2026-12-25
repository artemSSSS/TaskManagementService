# Task Management Service

A task management backend service plus an event listener service.
Stack: .NET 8, ASP.NET Core Web API, EF Core + PostgreSQL, RabbitMQ, OpenTelemetry, Docker Compose.

The repository contains two independent assignments from [Task.md](Task.md):

- **Task 1** — this service: task CRUD API + event listener (asynchronous event delivery via RabbitMQ outbox, synchronous history reads over HTTP).
- **Task 2** — a standalone SQL table-valued function returning daily payment totals per client ([`Task2-SqlFunction/`](Task2-SqlFunction)). It has its own docker compose stack and is fully self-contained.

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
| Event history of one task (via the API) | http://localhost:8080/api/tasks/{id}/events |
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

### List tasks (paged)

The list is paged so a large table is never returned (or sorted) in one request.
Tasks are ordered newest-first (by `CreatedAt`, tie-broken by `Id` for a stable page
boundary). The response is an envelope with the page items plus the total and the
applied `offset`/`limit`:

    { "items": [ ... ], "total": 1234, "offset": 0, "limit": 50 }

`limit` defaults to 50 and is clamped to 200; `offset` is clamped to `>= 0`.
Both are optional query parameters.

Windows (PowerShell):

    Invoke-RestMethod http://localhost:8080/api/tasks
    Invoke-RestMethod "http://localhost:8080/api/tasks?offset=50&limit=50"

macOS / Linux:

    curl -s http://localhost:8080/api/tasks
    curl -s "http://localhost:8080/api/tasks?offset=50&limit=50"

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

Every task change reaches the listener exactly once, and only through RabbitMQ
(the asynchronous channel — see the "Reliability" and "Inter-service communication" sections below).

### Ask the API for the event history of a single task (synchronous call)

Here the caller needs the answer immediately, so the API calls the listener
synchronously and waits for it. If the listener is down the API answers **503**
(it cannot fabricate the history locally, and an empty list would be misleading).

Windows (PowerShell):

    Invoke-RestMethod "http://localhost:8080/api/tasks/$($t.id)/events"

macOS / Linux:

    curl -s "http://localhost:8080/api/tasks/$id/events"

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

| Test file | What it verifies |
|---|---|
| `TaskServiceTests` | CRUD, partial updates, the request only writes a **pending** outbox row and never touches the broker, history reads delegate to the listener client |
| `TaskServiceEdgeCaseTests` | missing-entity paths, repeated deletes, exact max-length and unicode titles, idempotent updates, event payload matches state at commit time, cancelled tokens |
| `TaskServiceConcurrencyTests` | parallel creates/updates/deletes: no lost outbox messages, last-write-wins, exactly one delete winner, writes never serialise behind the broker |
| `TaskServiceConflictTests` | a lost database race becomes "not found" instead of an exception, and emits no event for the operation that was rolled back |
| `TaskControllerTests` | HTTP status mapping: 201/200/204/400/404, 503 when the listener is unavailable, 404 vs 200-empty for history, pagination clamping (limit to 200, negative offset to 0), response shape |
| `OutboxDispatcherTests` | claim → publish → mark: a message is marked delivered only after the publish succeeds, a failed publish leaves it pending for the next cycle, a broken payload doesn't block the loop, empty queue |
| `OutboxDispatcherEdgeCaseTests` | batching (oldest-first), mixed success/failure within a batch, malformed payloads, retry across cycles, large backlogs, repository failures |
| `MultiDispatcherTests` | horizontal scalability: with 1..16 dispatchers sharing one outbox every message is delivered **exactly once**; a failing dispatcher strands nothing (its rows stay pending and healthier ones pick them up); verified both against the repository contract and through several real `OutboxDispatcher` instances |
| `EventSerializationTests` | lossless round-trip of the event payload (all event types and statuses) |
| `EventStoreTests` / `EventStoreEdgeCaseTests` | 1000-event limit with exact eviction of the oldest, snapshot semantics, concurrent readers and writers, field fidelity |
| `EventStoreIdempotencyTests` | at-least-once dedup keyed on `EventId`: a redelivery is rejected and not stored twice, distinct events of the same task are both kept, a rejected duplicate consumes no capacity, eviction forgets an id |
| `TaskItemDomainTests` | stable numeric status values and the wire contract of the event payload (property names, unknown-field tolerance) |
| `ContractValidationTests` | `[Required]`/`[StringLength]` present on contracts, nullable status for partial update, `TaskResponse` mapping |
| `TaskServiceLoggingTests` | the write path logs nothing even when the broker would be down (the request never publishes); a history-read failure propagates (no misleading success log) |
| `OutboxCancellationReproTests` | regression for the original lost-event bug: a request cancelled before *or* after the commit never leaves a row marked delivered (the write only records a pending row), and the dispatcher still picks it up and delivers it |

## Integration tests (automated end-to-end)

`TaskManagement.Tests.Integration` contains real xUnit integration tests covering
all test cases from TEST_CASES.md. A shared fixture builds and starts the
whole stack via docker compose (PostgreSQL + RabbitMQ + listener + API), waits for
healthchecks, runs the tests against the live services and tears everything down
afterwards. The reliability tests actually kill the RabbitMQ broker and the listener
container mid-run and verify recovery.

| Test file | What it verifies |
|---|---|
| `CrudFlowTests` | TC-1..TC-6 and TC-10 through real HTTP: create, validate, list, update, delete, event trail, synchronous history read |
| `PaginationTests` | TC-12: paged list envelope and `total`, offset advancing without overlap/gaps, `limit` clamped to 200, negative offset clamped to 0, default limit 50, ordering by `CreatedAt`, malformed param -> 400 |
| `HistoryEndpointTests` | TC-13: synchronous history read, 404 for a non-existent or deleted task, 200 with events for an existing one |
| `RedeliveryTests` | TC-14: a redelivered event (same `EventId`) published straight to the broker is stored once; distinct events of the same task are both kept; a redelivery burst collapses to one |
| `ValidationTests` | malformed JSON, missing/empty/oversized fields, wrong content type, unknown routes and methods, bad ids, boundary lengths |
| `EdgeCaseFlowTests` | concurrent creates/updates/deletes of the same resource, update/delete races, max-length titles, full lifecycle event accounting |
| `ReliabilityTests` | TC-7, TC-8: broker and listener killed mid-run, the API keeps serving and no event is lost |
| `LoadTests` | sustained write throughput, burst spikes, mixed read/write traffic, update storms, a short soak for latency degradation — **local only, not run in CI** (see below) |
| `ScalabilityTests` | the write p99 curve across concurrency levels (1..128), async writes with the listener killed, synchronous history read vs a local read, sustained-load latency stability - **local only, not run in CI** (see below) |

Run it locally (requires Docker):

    dotnet test TaskManagement.Tests.Integration

Only functional tests, skipping the slow load ones:

    dotnet test TaskManagement.Tests.Integration --filter "Category!=Load"

Only load tests (local run, see the note below):

    dotnet test TaskManagement.Tests.Integration --filter "Category=Load"

In CI only the functional suite runs (unit + integration) on every push/PR
(see `.github/workflows/ci.yml`). The load suite is intentionally excluded from
CI: throughput/latency assertions (`p95 < 2s`, `> 100 req/s`) measure the runner
hardware, not the code — GitHub-hosted runners are shared 2-core VMs whose noise
makes such thresholds flaky (e.g. 500 creates taking 6.4s instead of 5.0s on a
loaded runner while p95 stays within bounds). Run them locally against the
docker compose stack, where the machine is yours and the numbers are meaningful.

#### What the high-load run shows (local numbers)

`ScalabilityTests` drives the stack harder than the functional suite and prints
the curve, so the sync/async decision can be judged by data:

*Write p99 vs concurrency* (250 creates per level, after a warm-up):

| concurrency | p99 | throughput |
|---|---|---|
| 1 | ~14 ms | ~116 req/s |
| 4 | ~25 ms | ~254 req/s |
| 8 | ~38 ms | ~263 req/s |
| 16 | ~69 ms | **~289 req/s** |
| 32 | ~119 ms | ~285 req/s |
| 64 | ~277 ms | ~256 req/s |
| 128 | ~632 ms | ~261 req/s |

The knee is around **c14-16**: throughput saturates near **~285 req/s** (a single
API container on a laptop), after which p99 grows roughly linearly - classic
closed-loop queueing, not a lock or a leak. Beyond the knee more clients simply
wait in line.

*Asynchronous writes stay decoupled:* with the listener killed, 300 creates at
concurrency 24 still gave p99 ~130 ms - a dead subscriber does not move write
latency, which is exactly why the write path is asynchronous.

*The price of the synchronous read:* under load (400 ops, concurrency 32) a local
`GET /api/tasks/{id}` (HTTP + Postgres) had p99 ~98 ms, while the synchronous
`GET /api/tasks/{id}/events` (HTTP + a second HTTP hop to the listener) had p99
~261 ms - a **~163 ms p99 penalty** for the extra network hop. That is the cost
we accept for an immediately-consistent answer instead of polling; it stays
bounded because it is confined to the read endpoint.

*No degradation over time:* 1500 creates at concurrency 32, split into four equal
time quarters, kept p99 flat (Q1 ~125 ms -> Q4 ~139 ms) - the write path is stable
under sustained load.

The numbers above are from one developer machine and will vary; the point is the
*shape* of the curve, and that the async write path is insensitive to subscriber
health while the sync read pays a small, bounded hop penalty.

TEST_CASES.md still documents the same scenarios as manual commands
(PowerShell and macOS/Linux variants) for interactive exploration.

### Cleanup

    docker compose down -v     # remove containers and database data

---

## Architecture

- **TaskManagement.Domain** — pure entities: `TaskItem`, `OutboxMessage`, `TaskChangedEvent` (each event carries a unique `EventId`, the idempotency key). Depends on nothing.
- **TaskManagement.Application** — repository interfaces, `TaskService` business logic, background `OutboxDispatcher` (guaranteed delivery, the **only** publisher of events), the `ITaskEventQueryClient` port for synchronous history reads, `PagedResult<T>` for paginated reads. Depends only on Domain + DI/Logging abstractions.
- **TaskManagement.Infrastructure** — implementations: EF Core (`EfTaskRepository` with a paged query, `EfOutboxRepository` claiming pending rows with `FOR UPDATE SKIP LOCKED` and marking them delivered after a successful publish, all inside one transaction), reliable `RabbitMqPublisher` (sets `MessageId = EventId`), HTTP client `ListenerEventClient` (read-only, synchronous), EF migrations (including an index on `Tasks.CreatedAt` for the ordered paged list).
- **TaskManagement.Api** — controllers, DataAnnotations validation, global exception handler (ProblemDetails), healthchecks, OpenTelemetry, the hosted `OutboxDispatcher`.
- **TaskEventsListener** — a separate service: RabbitMQ consumer (manual ack, auto-reconnect, **idempotent** — deduplicates redeliveries by `EventId`), read-only REST endpoints for the synchronous history query, bounded in-memory EventStore (max 1000 events).
- **TaskManagement.Tests** — 115 unit tests with no external dependencies: `TaskService` (CRUD, partial updates, pending-outbox semantics, history reads and concurrency-conflict scenarios), `OutboxDispatcher` (claim/publish/mark, retries, multi-dispatcher exactly-once scalability), event payload serialization, the listener's `EventStore` (memory bound, thread safety, idempotent dedup), API controllers and contracts (validation attributes, status mapping including 503/404, pagination clamping, DTO shape).
- **TaskManagement.Tests.Integration** — 80 end-to-end tests running against a real docker compose stack managed by a shared xUnit fixture: CRUD flows (including the synchronous history read), pagination, redelivery/idempotency (events published straight to the broker), request validation and routing edge cases, failure injection (RabbitMQ / listener killed mid-run), concurrency races through HTTP, and a load suite (throughput, bursts, soak, and a high-load p99 curve across concurrency levels).

## Inter-service communication: what is synchronous and what is asynchronous

The API and the listener talk to each other in two directions, and each direction uses the
communication style that fits the problem. Deliberately **not** one duplicated stream — writes
and reads are inherently different.

### Asynchronous — task change *events* (write path)

When a task is created, updated or deleted, the change and its event are committed in the same
database transaction (transactional outbox), and the event is delivered to the listener **only**
through RabbitMQ.

*Why asynchronous here:* this is a fan-out/notification concern in a large, high-load system.
The publisher must not be coupled to the number, speed or availability of subscribers. Wrapping
the user's request in a synchronous HTTP call to every subscriber would make p99 latency depend
on the slowest subscriber and would turn a subscriber outage into a user-visible failure.
The outbox + publisher-confirms path gives **at-least-once** delivery with retries instead.

*What we sacrifice:* **eventual consistency.** The listener may lag behind the write by a few
seconds (until the dispatcher runs) and, on redelivery, may receive a duplicate — which is why the
consumer is idempotent (it deduplicates a redelivery by the event's `EventId`). In exchange, the
write path stays fast and is immune to listener outages.

### Synchronous — task *history* reads (read path)

`GET /api/tasks/{id}/events` asks the listener for one task's event history over HTTP and **waits**
for the answer.

*Why synchronous here:* the caller needs the data *right now* to render the response. There is
nothing to decouple — the request cannot return before the data exists. An async/queue-based read
would either return a "come back later" ticket or require the API to poll, which is worse UX and
more moving parts for a simple query. A direct request/response call with a retry policy
(`StandardResilienceHandler`) is the simplest correct answer.

*What we sacrifice:* **availability coupling for this read.** When the listener is unreachable the
API returns **503** rather than a plausible-but-wrong empty list — the history genuinely lives in
the listener, and hiding its absence would be a lie. This trade-off is acceptable because it is
confined to the read endpoint: task CRUD never depends on the listener.

In short: **fire-and-forget writes are asynchronous (decoupled, eventual, at-least-once);
"answer me now" reads are synchronous (coupled, immediate, fail-fast with 503).**

## Reliability (production-grade decisions)

1. **Transactional Outbox.** Every event is written to the `OutboxMessages` table in the same
   transaction as the task change. The commit is either atomic together with the event, or doesn't happen at all.
2. **The dispatcher is the only publisher (relay poller).** A write request never contacts the
   broker: it just records a **pending** outbox row (`DeliveredAt` stays null). The background
   `OutboxDispatcher` every 5 seconds claims a batch of pending rows
   (`SELECT ... WHERE DeliveredAt IS NULL ORDER BY CreatedAt FOR UPDATE SKIP LOCKED`), publishes
   each to RabbitMQ with **publisher confirms**, and marks a row delivered **only after** the
   publish succeeded — all while holding the row locks, in one transaction. Several dispatchers
   (one per pod) can run at once: the claim is exclusive, so each message is delivered exactly
   once with no coordination. See `MultiDispatcherTests`.
3. **No lost events, and no "delivered but never published" row.** Because the delivered mark is
   written *after* the successful publish (never before), there is no window in which a row is
   recorded as delivered while the event was not actually sent. If publishing fails the row stays
   pending and the next cycle retries it; if the request is cancelled the row is already committed
   (pending) or not written at all — either way it is never left in a half-delivered state. This
   is the fix for the original bug, where the row was marked delivered *before* the publish and a
   cancelled compensating write left it "delivered" and invisible to the dispatcher forever
   (`OutboxCancellationReproTests`).
4. **Resilient RabbitMQ client with a bounded connect.** Lazy reconnect after a disconnect
   (the service doesn't die at startup and doesn't stop working forever), 30s heartbeat, confirm
   on every publish. Connect/handshake attempts are explicitly bounded (`RequestedConnectionTimeout`,
   `HandshakeContinuationTimeout`), so a dead broker fails fast instead of inheriting the OS TCP
   timeout (tens of seconds) and stalling the request.
5. **Consumer with manual ack, and idempotent.** A message is acknowledged only after successful
   processing; on failure — nack + requeue; the consumer loop automatically reconnects to the
   broker. Because delivery is at-least-once, a message can be redelivered (a requeue after a lost
   ack, or an outbox retry whose confirmation was lost) — so the consumer is **idempotent**: every
   event carries a unique `EventId` (used as the AMQP `MessageId`), and the listener ignores a
   redelivery it has already recorded. The dedup window equals the bounded EventStore capacity.
6. **Bounded list reads.** `GET /api/tasks` is paged (`offset`/`limit`, default 50, max 200) and
   ordered newest-first by `CreatedAt` (tie-broken by `Id` so a page boundary is stable) — the
   `CreatedAt` column is indexed, so a growing table is never fully loaded or sorted on every
   request, and a client cannot ask for an unbounded page.
7. **Writes are fully decoupled from subscribers.** A task change never touches RabbitMQ and never
   waits for the listener: the request only commits a pending outbox row and returns. A slow or dead
   broker therefore cannot slow the write path at all — there is no best-effort in-request publish to
   contend on. Delivery happens later, off the request, via the dispatcher.
8. **Delivery failure doesn't affect the business operation.** If RabbitMQ or the listener is
   unavailable, the user request still completes successfully — the event just waits its turn in
   the outbox until the dispatcher can publish it.
9. **EF migrations instead of EnsureCreated.** The DB schema is versioned (`Database.Migrate()` at startup).
10. **Healthchecks** at `/health`: the API checks PostgreSQL availability, the listener — RabbitMQ state.
11. **Observability**: structured logging in both services, OpenTelemetry traces with service names.
12. **Concurrency conflicts are business outcomes, not server errors.** When two requests race
    for the same task (two deletes, or an update against a delete), the loser's write affects zero
    rows. EF Core's `DbUpdateConcurrencyException` is translated by the repository into the
    application-level `TaskConflictException`, the change tracker is cleared so no orphan outbox row
    can be committed, and `TaskService` reports "not found" — the client gets 404 instead of 500,
    and subscribers never see an event for a change that was rolled back.

### How this is verified

| Item | Unit tests | Integration tests (TaskManagement.Tests.Integration) |
|---|---|---|
| 1. Transactional outbox | `TaskServiceTests` | TC-7 |
| 2. Dispatcher-only publishing (relay poller) | `OutboxDispatcherTests`, `MultiDispatcherTests` | TC-7, TC-8 |
| 3. No lost / no "delivered-but-unpublished" rows | `OutboxCancellationReproTests`, `OutboxDispatcherTests`, `MultiDispatcherTests` | TC-5, TC-7 |
| 4. Resilient RabbitMQ client | — | TC-7 |
| 5. Idempotent consumer (manual ack / reconnect) | `EventStoreIdempotencyTests` | TC-7, TC-8, TC-14 |
| 6. Paged, indexed list reads | `TaskControllerTests` | TC-12, `PaginationTests` |
| 7. Writes decoupled from subscribers (async) | `TaskServiceTests` | TC-8 |
| 8. Delivery failure doesn't affect the operation | `TaskServiceTests` | TC-7, TC-8 |
| 9. EF migrations | — | TC-1 (startup with a clean DB) |
| 10. Healthchecks | — | all TCs |
| 11. Observability | — | container logs |
| 12. Concurrency conflicts are 404, not 500 | `TaskServiceConflictTests`, `TaskServiceConcurrencyTests` | TC-9, `EdgeCaseFlowTests` |
| 13. Sync history read returns 503 when the listener is down | `TaskControllerTests`, `TaskServiceLoggingTests` | TC-10, TC-13 |

Items marked "—" in the unit-test column cannot be verified without a real
PostgreSQL/RabbitMQ (would require Testcontainers): there, the actual behavior of
`FOR UPDATE SKIP LOCKED` under contention, publisher confirms and manual ack is verified.
They are confirmed by the integration tests Tc7 and Tc8, which run against real
docker compose services both locally and in CI.

## Known limitations & next steps

These are conscious trade-offs for a self-contained test assignment, kept visible rather
than hidden. None affect the tested scenarios; each names the change that would harden it.

1. **The listener's event store is in-memory (max 1000 events).** It is a bounded cache, not
   a durable log: a listener restart loses everything, and the oldest events are evicted under
   load. This is why the store is sized and why the dedup window equals its capacity. Harden by
   persisting events (its own PostgreSQL table or a durable log) and deriving `GetByTaskId`
   from that store; the dedup key (`EventId`) and the read API stay the same.
2. **Delivery is not immediate — it waits for the next poll.** With the dispatcher as the only
   publisher there is no in-request publish, so an event typically reaches the broker within one
   polling interval (5 s) rather than instantly. This is the price of making the request never
   touch the broker and of the "mark only after publish" ordering that closed the old lost-event
   window (the row is now marked delivered *after* a successful publish, so a crash can only ever
   leave a row **pending**, which the dispatcher retries — never a row marked delivered but
   unpublished). Lower the interval (e.g. 1 s), or add LISTEN/NOTIFY or an in-process wake-up, to
   shrink the latency; the interval and batch size are the two knobs. A full analysis of the design
   space and how it scales to several dispatchers is in
   [`docs/outbox-delivery-redesign.md`](docs/outbox-delivery-redesign.md).
3. **Retries are fixed-interval, without backoff or a dead-letter queue.** The dispatcher re-tries
   every 5 s; a poison message (one that always fails to publish) is retried forever. `EventId`
   dedup makes delivery safe, but a poison message is never parked. Harden with exponential
   backoff plus a max-attempts counter and a dead-letter queue.
4. **No authentication, rate limiting or CORS.** The API is unguarded — fine for a local demo,
   not for production. The outbound listener call is hardened (resilience handler); the inbound
   edge is not.
5. **`offset`/`limit` paging is the simple choice.** It is unbounded in `offset` (a very deep page
   still scans) and, under concurrent writes, a page boundary can shift. A keyset/cursor API
   (`WHERE (CreatedAt, Id) < (@ts, @id)`) would be stable and cheaper at scale; the indexed
   `(CreatedAt, Id)` order is already the right foundation for it.

## Run locally without Docker

1. Start PostgreSQL and RabbitMQ any way you like (or `docker compose up -d postgres rabbitmq`).
2. `dotnet run --project TaskEventsListener`
3. `dotnet run --project TaskManagement.Api` (migrations are applied automatically)

All commands from "Basic usage" and the test cases in TEST_CASES.md can be run against the
locally running services. Unit tests: `dotnet test`.

---

## Task 2: SQL function for daily payment totals

An independent assignment (see Task.md, "Задание 2") implemented as a PostgreSQL
table-valued function. Everything lives in [`Task2-SqlFunction/`](Task2-SqlFunction)
and shares nothing with Task 1 — no build, no .NET code, just SQL scripts and a
compose file.

### What it does

`client.fn_client_daily_payments(p_client_id, p_sd, p_ed)` returns one row per day
over the interval `[p_sd .. p_ed]` (type `date`, inclusive on both ends): the total
payment amount for that day, or `0` if there were no payments. The interval may span
multiple years (a calendar is generated with `generate_series` and left-joined with
the actual daily sums).

Expected behavior from the task example (ClientId = 1, 2022-01-02 .. 2022-01-07):

    Dt          total_amount
    2022-01-02           0
    2022-01-03         100
    2022-01-04           0
    2022-01-05         450   (200 + 250)
    2022-01-06           0
    2022-01-07          50

### Files

| File | Purpose |
|---|---|
| `db/01_schema_and_function.sql` | Schema (`client.payments`), index, and the function itself |
| `db/02_tests.sql` | 15 automated checks: the two examples from the task + edge cases (boundary instants, single-day interval, client isolation, sorted/complete calendar, cross-year and leap-day intervals, negative amounts, multi-year spans, same-day summation, client without payments, swapped bounds) |
| `db/03_demo.sql` | Demo output shown by the tester container |
| `tester/run_tests.sh` | Tester entrypoint: runs the demo, then the tests; exits non-zero on any FAIL |
| `docker-compose.yml` | PostgreSQL (port 55432, applies `db/*.sql` on first start) + one-shot tester container |
| `run.ps1` / `run.sh` | One-command wrapper: start, verify, tear down |

### How to run and verify

One command does everything — starts PostgreSQL, applies the scripts automatically,
runs the tests in a one-shot tester container, prints the results and cleans up:

Windows:

    powershell -ExecutionPolicy Bypass -File Task2-SqlFunction\run.ps1

macOS / Linux:

    bash Task2-SqlFunction/run.sh

Expected ending of the output:

    === Function demo ===
    ... demo tables ...
    === Running automated tests (02_tests.sql) ===
    PASS
    ... (15 lines, one per test)
    RESULT: PASS — all tests passed successfully

Or manually with docker compose (keeps the database running so you can query it):

    docker compose -f Task2-SqlFunction/docker-compose.yml up --build

Then inspect the function directly (Postgres listens on host port **55432**, user/password `postgres`/`postgres`, database `payments`):

    SELECT * FROM client.fn_client_daily_payments(1, '2022-01-02', '2022-01-07');

And re-run the full test suite against the live database:

    docker exec -i task2-postgres psql -U postgres -d payments -t -A < Task2-SqlFunction/db/02_tests.sql

Every line should be `PASS`. To see what the tester container printed: `docker logs task2-tester`.

Cleanup:

    docker compose -f Task2-SqlFunction/docker-compose.yml down -v