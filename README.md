# Task Management Service

Backend-сервис управления задачами + сервис-слушатель событий.
Стек: .NET 8, ASP.NET Core Web API, EF Core + PostgreSQL, RabbitMQ, OpenTelemetry, Docker Compose.

---

## Быстрый старт

Требуется только Docker Desktop. Все команды — из корня репозитория:

    docker compose up --build -d

Дождаться `Healthy` (займёт ~30 секунд с первой сборкой):

    docker compose ps

| Что | Адрес |
|---|---|
| Swagger API (только Development) | http://localhost:8080/swagger |
| Healthcheck API (БД + всё сразу) | http://localhost:8080/health |
| Healthcheck слушателя (проверяет RabbitMQ) | http://localhost:8081/health |
| Накопленные события у слушателя | http://localhost:8081/api/task-events |
| RabbitMQ Management UI | http://localhost:15672 (guest / guest) |

---

## Тест-кейсы для проверки

Все команды в стиле PowerShell (`Invoke-RestMethod`). Для bash/curl приведены эквиваленты ниже.

### TC-1. Успешное создание задачи

**Ожидаемый результат:** HTTP 201, тело ответа с `id`, `status = 0` (New), равными `createdAt` и `updatedAt`.

    $t = Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Buy milk","description":"Test case 1"}'
    $t

```bash
curl -X POST http://localhost:8080/api/tasks \
  -H "Content-Type: application/json" \
  -d '{"title":"Buy milk","description":"Test case 1"}'
```

### TC-2. Валидация: пустой title отклоняется

**Ожидаемый результат:** HTTP 400 (Bad Request). Сервис не падает, ошибка формата ProblemDetails.

    try {
      Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
        -ContentType "application/json" -Body '{"title":""}'
    } catch { $_.Exception.Response.StatusCode }   # => BadRequest

### TC-3. Получение задач

**Ожидаемый результат:** HTTP 200, массив со созданной задачей.

    Invoke-RestMethod http://localhost:8080/api/tasks

### TC-4. Изменение статуса (New -> InProgress)

**Ожидаемый результат:** HTTP 200, `status = 1`, поле `updatedAt` увеличилось, `title` не изменилось (частичное обновление).

    Invoke-RestMethod -Method Put "http://localhost:8080/api/tasks/$($t.id)" `
      -ContentType "application/json" -Body '{"status":1}'

Статусы: `0 = New`, `1 = InProgress`, `2 = Done`.

### TC-5. События дошли до слушателя по обоим каналам

**Ожидаемый результат:** на каждое действие — **ровно 2 записи**: одна из синхронного HTTP-вызова, одна из RabbitMQ. Т.е. для Created + Updated ожидаем 4 записи и **никаких дубликатов** (по 3+ от каждого канала).

    Start-Sleep -Seconds 8
    Invoke-RestMethod http://localhost:8081/api/task-events |
      Where-Object { $_.taskId -eq $t.id } |
      Format-Table eventType, status

Параллельно можно посмотреть лог слушателя — там видно оба источника:

    docker compose logs listener | Select-String "task event received"
    # "Task event received: ..."        <- синхронный HTTP вызов
    # "RabbitMQ task event received..." <- событие из очереди

### TC-6. Удаление

**Ожидаемый результат:** HTTP 204. GET по удалённому id — 404.

    Invoke-RestMethod -Method Delete "http://localhost:8080/api/tasks/$($t.id)"
    try { Invoke-RestMethod "http://localhost:8080/api/tasks/$($t.id)" }
    catch { $_.Exception.Response.StatusCode }   # => NotFound

### TC-7. НАДЁЖНОСТЬ: API работает при полностью мёртвом RabbitMQ, события не теряются

Это главный тест «продакшн-уровня». Погасить брокер, выполнить операции, включить обратно и убедиться, что события **дорисуются**.

    # 1. Уронить RabbitMQ
    docker compose stop rabbitmq

    # 2. Создать задачу НЕСМОТРЯ на мёртвый брокер — API отвечает 201 как ни в чём не бывало
    Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" -Body '{"title":"Survivor","description":"Created while RabbitMQ is down"}'

    # 3. Убедиться, что healthcheck честно показывает деградацию, но API живой
    Invoke-RestMethod http://localhost:8080/health

    # 4. Вернуть брокер
    docker compose start rabbitmq

    # 5. Подждать ~15 секунд (цикл outbox-диспетчера — 5 секунд)
    Start-Sleep -Seconds 15

    # 6. Проверить: событие Survivor ДОШЛО до слушателя через RabbitMQ
    docker compose logs listener | Select-String "Survivor"
    # => "RabbitMQ task event received: Created ... Survivor ..."

Почему это работает (см. раздел «Надёжность»): событие, созданное при упавшем RabbitMQ,
сохранено в таблице `OutboxMessages` в той же транзакции, что и задача, а фоновый диспетчер
после возврата брокера доставляет его с publisher confirms. Потерять событие невозможно
физически — строка хранится в PostgreSQL до момента подтверждения доставки.

Проверить содержимое outbox вручную (необязательно, все записи уже доставлены):

    # ожидаем 0 недоставленных сообщений после TC-7 step 5
    docker compose exec postgres psql -U postgres -d tasks -c \
      'SELECT count(*) FROM "OutboxMessages" WHERE "DeliveredAt" IS NULL;'

### TC-8. Unit-тесты

    dotnet test

Ожидаемый результат: **7 passed**, включая тесты сценариев отказов:
отказ RabbitMQ и отказ слушателя не ломают операцию с задачей, событие остаётся в outbox
для гарантированного ретрая.

### Очистка

    docker compose down -v     # удалить контейнеры и данные БД

---

## Архитектура

- **TaskManagement.Domain** — чистые сущности: `TaskItem`, `OutboxMessage`, `TaskChangedEvent`. Ни от чего не зависит.
- **TaskManagement.Application** — интерфейсы репозиториев, бизнес-логика `TaskService`, фоновый `OutboxDispatcher` (гарантированная доставка). Зависит только от Domain + абстракций DI/Logging.
- **TaskManagement.Infrastructure** — реализации: EF Core (`EfTaskRepository`, `EfOutboxRepository` с `FOR UPDATE SKIP LOCKED`), надёжный `RabbitMqPublisher`, HTTP-клиент `SyncEventClient`, EF-миграции.
- **TaskManagement.Api** — контроллеры, DataAnnotations-валидация, глобальный обработчик исключений (ProblemDetails), healthchecks, Swagger (только Dev), OpenTelemetry.
- **TaskEventsListener** — отдельный сервис: REST endpoint для синхронных уведомлений + RabbitMQ consumer (manual ack, авто-reconnect), ограниченный in-memory EventStore (max 1000 событий).
- **TaskManagement.Tests** — unit-тесты `TaskService` (CRUD, частично обновления, отказные сценарии доставки).

## Надёжность (production-grade решения)

1. **Transactional Outbox.** Каждое событие пишется в таблицу `OutboxMessages` одной
   транзакцией с изменением задачи. Коммит либо атомарен вместе с событием, либо не происходит вовсе.
2. **Гарантированная доставка (at-least-once).** Фоновый `OutboxDispatcher` каждые 5 секунд
   забирает недоставленные сообщения атомарно (`UPDATE ... FOR UPDATE SKIP LOCKED` — без гонок
   и дублей между экземплярами) и публикует их в RabbitMQ с **publisher confirms**.
3. **Никаких дублей при healthy-брокере.** Быстрая публикация выполняется сразу; outbox-запись
   помечается доставленной в той же транзакции — диспетчер её уже не увидит. При сбое быстрой
   публикации запись возвращается в очередь и уходит ретраем.
4. **Резильентный RabbitMQ-клиент.** Ленивое переподключение после обрыва (сервис не умирает
   на старте и не перестаёт работать навсегда), heartbeat 30s, подтверждение каждой публикации.
5. **Consumer с manual ack.** Сообщение подтверждается только после успешной обработки;
   при ошибке — nack + requeue. Consumer-цикл автоматически переподключается к брокеру.
6. **Retry синхронного вызова.** `StandardResilienceHandler` (exponential backoff) на временные
   сбои слушателя; таймаут 10 секунд.
7. **Отказ delivery не влияет на бизнес-операцию.** Если RabbitMQ или слушатель недоступны,
   запрос пользователя всё равно завершается успехом — событие ждёт своей очереди в outbox.
8. **EF-миграции вместо EnsureCreated.** Схема БД версионируется (`Database.Migrate()` при старте).
9. **Healthchecks** `/health`: API проверяет доступность PostgreSQL, слушатель — состояние RabbitMQ.
10. **Observability**: structured logging в обоих сервисах, OpenTelemetry-трассировки с именем сервиса.

## Локальный запуск без Docker

1. Поднять PostgreSQL и RabbitMQ любым удобным способом (или `docker compose up -d postgres rabbitmq`).
2. `dotnet run --project TaskEventsListener`
3. `dotnet run --project TaskManagement.Api` (миграции применятся автоматически)
4. Открыть http://localhost:8080/swagger

Тесты: `dotnet test`.