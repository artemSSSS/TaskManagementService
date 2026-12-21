# Test Cases

Manual end-to-end test cases for the running system (Docker Compose).
Commands are given per platform: PowerShell (Windows, and PowerShell 7+ on macOS/Linux)
and bash/curl (macOS, Linux). Docker commands are identical on all platforms.

The same cases are automated in `TaskManagement.Tests.Integration` and can run without Docker —
see "Run locally without Docker" in the README.

---

## TC-1. Successful task creation

**Expected result:** HTTP 201, response body with `id`, `status = 0` (New), equal `createdAt` and `updatedAt`.

Windows (PowerShell):

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Buy milk","description":"Test case 1"}'
    $t

macOS / Linux:

    t=$(curl -s -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" \
      -d '{"title":"Buy milk","description":"Test case 1"}')
    echo "$t"

## TC-2. Validation: empty title is rejected

**Expected result:** HTTP 400 (Bad Request). The service does not crash; error is in ProblemDetails format.

Windows (PowerShell):

    try {
      Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
        -ContentType "application/json" -Body '{"title":""}'
    } catch { $_.Exception.Response.StatusCode }   # => BadRequest

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" -d '{"title":""}'
    # => 400

## TC-3. Retrieving tasks (paged)

**Expected result:** HTTP 200, a paged envelope `{ items, total, offset, limit }` where `items`
contains the created task. The list is paged so a growing table is never returned in one request.

Windows (PowerShell):

    Invoke-RestMethod http://localhost:8080/api/tasks
    # { items = [...], total = N, offset = 0, limit = 50 }

macOS / Linux:

    curl -s http://localhost:8080/api/tasks
    # {"items":[...],"total":N,"offset":0,"limit":50}

## TC-4. Status change (New -> InProgress)

**Expected result:** HTTP 200, `status = 1`, the `updatedAt` field advanced, `title` unchanged (partial update).

Windows (PowerShell):

    Invoke-RestMethod -Method Put "http://localhost:8080/api/tasks/$($t.id)" `
      -ContentType "application/json" -Body '{"status":1}'

macOS / Linux:

    id=$(echo "$t" | jq -r .id)
    curl -s -X PUT "http://localhost:8080/api/tasks/$id" \
      -H "Content-Type: application/json" -d '{"status":1}'

Statuses: `0 = New`, `1 = InProgress`, `2 = Done`.

## TC-5. Events reach the listener via RabbitMQ (exactly once)

**Expected result:** for each action — **exactly 1 entry**. Events are delivered only
asynchronously through RabbitMQ (see "Inter-service communication" in the README). So for
Created + Updated we expect 2 entries and **no duplicates** (no 3+ entries).

Windows (PowerShell):

    Start-Sleep -Seconds 8
    Invoke-RestMethod http://localhost:8081/api/task-events |
      Where-Object { $_.taskId -eq $t.id } |
      Format-Table eventType, status

macOS / Linux:

    sleep 8
    curl -s http://localhost:8081/api/task-events

You can also check the listener log — the event arrives over the queue (any platform):

    docker compose logs listener | grep "RabbitMQ task event received"
    # "RabbitMQ task event received..." <- event from the queue (the only channel)

## TC-6. Deletion

**Expected result:** HTTP 204. GET for the deleted id — 404.

Windows (PowerShell):

    Invoke-RestMethod -Method Delete "http://localhost:8080/api/tasks/$($t.id)"
    try { Invoke-RestMethod "http://localhost:8080/api/tasks/$($t.id)" }
    catch { $_.Exception.Response.StatusCode }   # => NotFound

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" -X DELETE "http://localhost:8080/api/tasks/$id"
    # => 204
    curl -s -o /dev/null -w "%{http_code}\n" "http://localhost:8080/api/tasks/$id"
    # => 404

## TC-7. RELIABILITY: API keeps working with a fully dead RabbitMQ, no events are lost

The main "production-grade" test. Kill the broker, perform operations, bring it back and verify that the events **are delivered afterwards**.

Step 1 — Kill RabbitMQ (same on all platforms):

    docker compose stop rabbitmq

Step 2 — Create a task DESPITE the dead broker — the API responds 201 as if nothing happened:

Windows (PowerShell):

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Survivor","description":"Created while RabbitMQ is down"}'
    $t

macOS / Linux:

    t=$(curl -s -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" \
      -d '{"title":"Survivor","description":"Created while RabbitMQ is down"}')
    echo "$t"

Step 3 — Make sure the listener healthcheck honestly shows the degradation (503), while the API is alive:

Windows (PowerShell):

    (Invoke-WebRequest -Uri http://localhost:8081/health -UseBasicParsing -SkipHttpErrorCheck).StatusCode   # => 503
    (Invoke-WebRequest -Uri http://localhost:8080/health -UseBasicParsing).StatusCode   # => 200

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" http://localhost:8081/health   # => 503
    curl -s -o /dev/null -w "%{http_code}\n" http://localhost:8080/health   # => 200

Step 4 — Bring the broker back (same on all platforms):

    docker compose start rabbitmq

Step 5 — Wait ~15 seconds (the outbox dispatcher loop runs every 5 seconds):

Windows (PowerShell):

    Start-Sleep -Seconds 15

macOS / Linux:

    sleep 15

Step 6 — Verify: the Survivor event REACHED the listener via RabbitMQ:

Windows (PowerShell):

    docker compose logs listener | Select-String "Survivor"
    # => "RabbitMQ task event received: Created ... Survivor ..."

macOS / Linux:

    docker compose logs listener | grep "Survivor"
    # => "RabbitMQ task event received: Created ... Survivor ..."

Why this works (see "Reliability" in the README): an event created while RabbitMQ was down is
stored in the `OutboxMessages` table in the same transaction as the task, and the background
dispatcher delivers it with publisher confirms once the broker is back. Losing the event is
physically impossible — the row lives in PostgreSQL until delivery is confirmed.

Inspect the outbox manually (optional; all messages should already be delivered):

Windows (PowerShell):

    docker compose exec -T postgres psql -U postgres -d tasks -t -A -c 'SELECT count(*) FROM "OutboxMessages" WHERE "DeliveredAt" IS NULL;'

macOS / Linux:

    docker compose exec -T postgres psql -U postgres -d tasks -t -A -c \\
      'SELECT count(*) FROM "OutboxMessages" WHERE "DeliveredAt" IS NULL;'

Expected: `0` (all delivered after step 5).

## TC-8. Listener degradation: task CRUD is unaffected by a dead listener

Kill the listener, create a task — the API must respond 201 and stay fast: the write path is
asynchronous and never waits for the listener (the event simply waits in the outbox / queue
until the listener returns).

Step 1 — Kill the listener (same on all platforms):

    docker compose stop listener

Step 2 — Create a task — expect 201 and a fast response (well under 1 second):

Windows (PowerShell):

    $sw = [Diagnostics.Stopwatch]::StartNew()
    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Listener down","description":"Crud must not depend on the listener"}'
    $sw.Stop(); $sw.ElapsedMilliseconds   # writes are async; the response does not wait for the listener
    $t

macOS / Linux:

    time curl -s -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" \
      -d '{"title":"Listener down","description":"Crud must not depend on the listener"}'

Step 3 — API health is unaffected by the listener:

Windows (PowerShell):

    (Invoke-WebRequest -Uri http://localhost:8080/health -UseBasicParsing).StatusCode   # => 200

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" http://localhost:8080/health   # => 200

Step 4 — Bring the listener back — RabbitMQ redelivers the event:

    docker compose start listener

Windows (PowerShell):

    Start-Sleep -Seconds 15
    docker compose logs listener | Select-String "Listener down"
    # => "RabbitMQ task event received: Created ... Listener down ..."

macOS / Linux:

    sleep 15
    docker compose logs listener | grep "Listener down"
    # => "RabbitMQ task event received: Created ... Listener down ..."

(No sync-notification warning is expected in the API log any more: the write path no longer
makes a synchronous call to the listener. See TC-10 for the synchronous *read* path.)

## TC-9. CONCURRENCY: a lost delete race returns 404, never 500

Several clients deleting the same task at the same instant race in the database.
Exactly one wins (204); the others must be told the task is gone (404).
A lost race is a normal business outcome, so the API must **never** answer 5xx.

Windows (PowerShell):

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" -Body '{"title":"race"}'
    $client = New-Object System.Net.Http.HttpClient
    $reqs = 1..8 | ForEach-Object { $client.DeleteAsync("http://localhost:8080/api/tasks/$($t.id)") }
    [System.Threading.Tasks.Task]::WaitAll($reqs)
    $reqs | ForEach-Object { [int]$_.Result.StatusCode } | Group-Object |
      Format-Table Name, Count
    # expected: one 204, the rest 404, no 500

macOS / Linux:

    id=$(curl -s -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" -d '{"title":"race"}' | jq -r .id)
    for i in $(seq 8); do
      curl -s -o /dev/null -w "%{http_code}\n" -X DELETE "http://localhost:8080/api/tasks/$id" &
    done
    wait
    # expected: one 204, the rest 404, no 500

Why it works: the row is loaded, then deleted; if a concurrent transaction removed it
first, the database reports that zero rows were affected. EF Core raises
`DbUpdateConcurrencyException`, the repository translates it into the application-level
`TaskConflictException` and rolls the unit of work back (so no orphan outbox event is
committed), and `TaskService` turns it into "not found". The same applies to a PUT that
loses a race with a DELETE: it gets 404 instead of 500.

## TC-10. Synchronous history read: 200 when the listener is up, 503 when it is down

The one synchronous cross-service call is the read of a task's event history. Unlike writes,
it must answer immediately, so it fails fast with 503 when the listener cannot be reached.

Step 1 — Create a task and wait for its event to reach the listener (via RabbitMQ):

Windows (PowerShell):

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" -Body '{"title":"History demo"}'
    Start-Sleep -Seconds 8
    Invoke-RestMethod "http://localhost:8080/api/tasks/$($t.id)/events"
    # => 200 with a JSON array of events for this task

macOS / Linux:

    id=$(curl -s -X POST http://localhost:8080/api/tasks \
      -H "Content-Type: application/json" -d '{"title":"History demo"}' | jq -r .id)
    sleep 8
    curl -s "http://localhost:8080/api/tasks/$id/events"
    # => 200 with a JSON array of events for this task

Step 2 — Kill the listener and repeat the read — expect 503 (not 200 with an empty list):

    docker compose stop listener

Windows (PowerShell):

    (Invoke-WebRequest -Uri "http://localhost:8080/api/tasks/$($t.id)/events" `
      -UseBasicParsing -SkipHttpErrorCheck).StatusCode   # => 503

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" "http://localhost:8080/api/tasks/$id/events"
    # => 503

Step 3 — Confirm CRUD still works while the listener is down (the read path's coupling is
confined to this endpoint):

Windows (PowerShell):

    (Invoke-WebRequest -Uri http://localhost:8080/api/tasks -UseBasicParsing).StatusCode   # => 200

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" http://localhost:8080/api/tasks   # => 200

    docker compose start listener   # restore for later tests

## TC-11. High load: where does p99 grow, and does the write path degrade?

The "imagine a large system under high load" question, answered with the automated
`ScalabilityTests` (they print the whole curve). Run the load subset locally:

    dotnet test TaskManagement.Tests.Integration --filter "Category=Load"

**Expected result (observed on a developer machine):** the write path scales up to a knee and
then queues predictably; the asynchronous write path is immune to subscriber health; the
synchronous read pays a small, bounded penalty.

Write p99 vs concurrency (250 creates per level):

| concurrency | p99 | throughput |
|---|---|---|
| 1 | ~14 ms | ~116 req/s |
| 4 | ~25 ms | ~254 req/s |
| 8 | ~38 ms | ~263 req/s |
| 16 | ~69 ms | ~289 req/s (knee) |
| 32 | ~119 ms | ~285 req/s |
| 64 | ~277 ms | ~256 req/s |
| 128 | ~632 ms | ~261 req/s |

* Throughput saturates near ~285 req/s (one API container); beyond the knee p99 grows
  roughly linearly - queueing, not a lock or a leak.
* With the listener killed, 300 creates at concurrency 24 still gave p99 ~130 ms: a dead
  subscriber never moves write latency (this is why writes are asynchronous).
* Synchronous history read vs a local read under load: p99 ~261 ms vs ~98 ms - a ~163 ms
  penalty for the extra network hop (the price of the synchronous choice).

You can reproduce the shape manually by hammering the create endpoint, e.g. on
PowerShell with a burst of parallel requests and checking that no request fails and
latency stays within bounds:

Windows (PowerShell):

    $client = New-Object System.Net.Http.HttpClient
    $body = '{"title":"load"}'
    1..200 | ForEach-Object {
      $c = New-Object System.Net.Http.StringContent($body, [Text.Encoding]::UTF8, "application/json")
      $client.PostAsync("http://localhost:8080/api/tasks", $c)
    } | ForEach-Object { $_.Result.StatusCode } | Group-Object | Format-Table Name, Count
    # expected: 200x Created (201), no 5xx

macOS / Linux:

    for i in $(seq 200); do
      curl -s -o /dev/null -w "%{http_code}\n" -X POST http://localhost:8080/api/tasks \
        -H "Content-Type: application/json" -d '{"title":"load"}' &
    done | sort | uniq -c
    # expected: 200x 201

## TC-12. PAGINATION: the list is bounded and clamps unsafe values

The list endpoint never returns the whole table: `limit` is clamped to 200 and `offset` to `>= 0`,
and the response envelopes the page with the total, so a client can paginate without ever loading
an unbounded result set. Ordering is newest-first by `CreatedAt` (indexed), tie-broken by `Id` so a
page boundary is stable even when tasks share a timestamp.

Windows (PowerShell):

    # an oversized limit is clamped to 200, not rejected
    $p = Invoke-RestMethod "http://localhost:8080/api/tasks?limit=100000"
    $p.limit      # => 200
    $p.total      # => total number of tasks

    # a negative offset is clamped to 0
    $p2 = Invoke-RestMethod "http://localhost:8080/api/tasks?offset=-5&limit=10"
    $p2.offset    # => 0

macOS / Linux:

    curl -s "http://localhost:8080/api/tasks?limit=100000" | jq .limit    # => 200
    curl -s "http://localhost:8080/api/tasks?offset=-5&limit=10" | jq .offset   # => 0

Paging through without overlap or gaps (each page advances `offset` by `limit`):

Windows (PowerShell):

    Invoke-RestMethod "http://localhost:8080/api/tasks?offset=0&limit=2"
    Invoke-RestMethod "http://localhost:8080/api/tasks?offset=2&limit=2"

macOS / Linux:

    curl -s "http://localhost:8080/api/tasks?offset=0&limit=2"
    curl -s "http://localhost:8080/api/tasks?offset=2&limit=2"

A malformed value is a client error (400), never a server error:

Windows (PowerShell):

    try { Invoke-RestMethod "http://localhost:8080/api/tasks?limit=abc" }
    catch { $_.Exception.Response.StatusCode }   # => BadRequest

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" "http://localhost:8080/api/tasks?limit=abc"   # => 400

## TC-13. History of a non-existent task: 404, not an empty list

`GET /api/tasks/{id}/events` distinguishes "no such task" from "task with no history yet":
a random (non-existent) id must answer **404**, while an existing task with no events answers
**200** with an empty array. This keeps a typo in the id from silently looking like an empty history.

Windows (PowerShell):

    $ghost = [guid]::NewGuid()
    try { Invoke-RestMethod "http://localhost:8080/api/tasks/$ghost/events" }
    catch { $_.Exception.Response.StatusCode }   # => NotFound

macOS / Linux:

    curl -s -o /dev/null -w "%{http_code}\n" "http://localhost:8080/api/tasks/$(uuidgen --random)/events"
    # => 404

## TC-14. AT-LEAST-ONCE: a redelivered event is stored only once

Delivery is at-least-once, so the same event can arrive twice (a requeue after a lost ack, or an
outbox retry whose confirmation was lost). The consumer is idempotent, keyed on the event's
`EventId` (published as the AMQP `MessageId`): a redelivery is acknowledged but not stored twice.

This case is covered end-to-end by `RedeliveryTests` (they publish the same message to the broker
twice and assert the listener stores one event). Run them with the integration suite:

    dotnet test TaskManagement.Tests.Integration --filter "FullyQualifiedName~RedeliveryTests"

**Expected result:** two identical deliveries in, exactly one stored event out. Two events with
*different* `EventId` for the same task are both stored.

Why it works: the listener's `EventStore` keeps a set of seen `EventId`s; `Add` returns false for
an id already recorded, and `RabbitMqConsumer` logs and ignores such a duplicate (still acking it so
it is not requeued again). The dedup window equals the bounded EventStore capacity (1000 events).

## Cleanup

    docker compose down -v     # remove containers and database data