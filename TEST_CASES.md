# Test Cases

Manual end-to-end test cases for the running system (Docker Compose).
All commands are PowerShell-style (`Invoke-RestMethod`); bash/curl equivalents are shown where relevant.

The same cases run without Docker are possible — see "Run locally without Docker" in the README.

---

## TC-1. Successful task creation

**Expected result:** HTTP 201, response body with `id`, `status = 0` (New), equal `createdAt` and `updatedAt`.

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Buy milk","description":"Test case 1"}'
    $t

```bash
curl -X POST http://localhost:8080/api/tasks \
  -H "Content-Type: application/json" \
  -d '{"title":"Buy milk","description":"Test case 1"}'
```

## TC-2. Validation: empty title is rejected

**Expected result:** HTTP 400 (Bad Request). The service does not crash; error is in ProblemDetails format.

    try {
      Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
        -ContentType "application/json" -Body '{"title":""}'
    } catch { $_.Exception.Response.StatusCode }   # => BadRequest

## TC-3. Retrieving tasks

**Expected result:** HTTP 200, an array containing the created task.

    Invoke-RestMethod http://localhost:8080/api/tasks

## TC-4. Status change (New -> InProgress)

**Expected result:** HTTP 200, `status = 1`, the `updatedAt` field advanced, `title` unchanged (partial update).

    Invoke-RestMethod -Method Put "http://localhost:8080/api/tasks/$($t.id)" `
      -ContentType "application/json" -Body '{"status":1}'

Statuses: `0 = New`, `1 = InProgress`, `2 = Done`.

## TC-5. Events reach the listener via both channels

**Expected result:** for each action — **exactly 2 entries**: one from the synchronous HTTP call, one from RabbitMQ. So for Created + Updated we expect 4 entries and **no duplicates** (no 3+ entries from each channel).

    Start-Sleep -Seconds 8
    Invoke-RestMethod http://localhost:8081/api/task-events |
      Where-Object { $_.taskId -eq $t.id } |
      Format-Table eventType, status

You can also check the listener log — both sources are visible there:

    docker compose logs listener | Select-String "task event received"
    # "Task event received: ..."        <- synchronous HTTP call
    # "RabbitMQ task event received..." <- event from the queue

## TC-6. Deletion

**Expected result:** HTTP 204. GET for the deleted id — 404.

    Invoke-RestMethod -Method Delete "http://localhost:8080/api/tasks/$($t.id)"
    try { Invoke-RestMethod "http://localhost:8080/api/tasks/$($t.id)" }
    catch { $_.Exception.Response.StatusCode }   # => NotFound

## TC-7. RELIABILITY: API keeps working with a fully dead RabbitMQ, no events are lost

The main "production-grade" test. Kill the broker, perform operations, bring it back and verify that the events **are delivered afterwards**.

    # 1. Kill RabbitMQ
    docker compose stop rabbitmq

    # 2. Create a task DESPITE the dead broker — the API responds 201 as if nothing happened
    Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" -Body '{"title":"Survivor","description":"Created while RabbitMQ is down"}'

    # 3. Make sure the healthcheck honestly shows the degradation, while the API is alive
    Invoke-RestMethod http://localhost:8080/health

    # 4. Bring the broker back
    docker compose start rabbitmq

    # 5. Wait ~15 seconds (the outbox dispatcher loop runs every 5 seconds)
    Start-Sleep -Seconds 15

    # 6. Verify: the Survivor event REACHED the listener via RabbitMQ
    docker compose logs listener | Select-String "Survivor"
    # => "RabbitMQ task event received: Created ... Survivor ..."

Why this works (see "Reliability" in the README): an event created while RabbitMQ was down is
stored in the `OutboxMessages` table in the same transaction as the task, and the background
dispatcher delivers it with publisher confirms once the broker is back. Losing the event is
physically impossible — the row lives in PostgreSQL until delivery is confirmed.

Inspect the outbox manually (optional; all messages should already be delivered):

    # expected: 0 undelivered messages after TC-7 step 5
    docker compose exec postgres psql -U postgres -d tasks -c \
      'SELECT count(*) FROM "OutboxMessages" WHERE "DeliveredAt" IS NULL;'

## TC-8. Listener degradation: the task is created, the sync call does not break the operation

Kill the listener, create a task — the API must respond 201 (the event goes to the outbox,
the sync call will retry in the background and fail without affecting the request).

    # 1. Kill the listener
    docker compose stop listener

    # 2. Create a task — expect 201 and a fast response (under 1 second)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Listener down","description":"Sync notify must not break the request"}'
    $sw.Stop(); $sw.ElapsedMilliseconds   # the sync channel goes to the background; the response does not wait for it

    # 3. The listener healthcheck honestly shows the degradation
    Invoke-RestMethod http://localhost:8081/health

    # 4. Bring the listener back — the RabbitMQ channel redelivers the event
    docker compose start listener
    Start-Sleep -Seconds 15
    docker compose logs listener | Select-String "Listener down"
    # => "RabbitMQ task event received: Created ... Listener down ..."

    # 5. The API log will contain a warning about the failed sync notification —
    #    this is expected and marked as non-critical:
    docker compose logs api | Select-String "Sync listener notification failed"

## Cleanup

    docker compose down -v     # remove containers and database data