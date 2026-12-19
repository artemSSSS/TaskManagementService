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
| API задач | http://localhost:8080/api/tasks |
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

### TC-8. Деградация слушателя: задача создаётся, синхронный вызов не ломает операцию

Гасим слушателя, создаём задачу — API обязан ответить 201 (событие уйдёт в outbox,
синхронный вызов отработает в retry и падает без влияния на запрос).

    # 1. Уронить слушателя
    docker compose stop listener

    # 2. Создать задачу — ожидаем 201 и быстрый ответ (менее 1 секунды)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Invoke-RestMethod -Method Post http://localhost:8080/api/tasks `
      -ContentType "application/json" `
      -Body '{"title":"Listener down","description":"Sync notify must not break the request"}'
    $sw.Stop(); $sw.ElapsedMilliseconds   # синхронный канал уходит в фон, ответ не ждёт его

    # 3. Healthcheck слушателя честно показывает деградацию
    Invoke-RestMethod http://localhost:8081/health

    # 4. Вернуть слушателя — RabbitMQ-канал дооставит событие
    docker compose start listener
    Start-Sleep -Seconds 15
    docker compose logs listener | Select-String "Listener down"
    # => "RabbitMQ task event received: Created ... Listener down ..."

    # 5. В логах API будет warning о неудачном sync-уведомлении —
    #    это ожидаемо и помечено как некритичное:
    docker compose logs api | Select-String "Sync listener notification failed"

### TC-9. Unit-тесты

    dotnet test

Ожидаемый результат: **31 passed**, 0 failed. Покрытые области:

| Файл тестов | Что проверяет | Кейсов |
|---|---|---|
| `TaskServiceTests` | CRUD, частичные обновления, отказ RabbitMQ/слушателя не ломают операцию, событие остаётся в outbox, медленный слушатель не задерживает ответ | 10 |
| `OutboxDispatcherTests` | доставка и пометка, возврат в очередь при сбое публикации, битый payload не блокирует цикл, пустая очередь | 4 |
| `EventSerializationTests` | round-trip payload события без потерь (все типы событий и статусы) | 5 |
| `EventStoreTests` | лимит 1000 событий с вытеснением старых, хронологический порядок, работа из 4 потоков | 4 |
| `ContractValidationTests` | наличие `[Required]`/`[StringLength]` на контрактах, nullable-статус для partial update, маппинг `TaskResponse` | 8 |

Запуск отдельных групп:

    dotnet test --filter "FullyQualifiedName~OutboxDispatcherTests"
    dotnet test --filter "FullyQualifiedName~EventStoreTests"

### Очистка

    docker compose down -v     # удалить контейнеры и данные БД

---

## Архитектура

- **TaskManagement.Domain** — чистые сущности: `TaskItem`, `OutboxMessage`, `TaskChangedEvent`. Ни от чего не зависит.
- **TaskManagement.Application** — интерфейсы репозиториев, бизнес-логика `TaskService`, фоновый `OutboxDispatcher` (гарантированная доставка), фоновая best-effort отправка sync-уведомлений. Зависит только от Domain + абстракций DI/Logging.
- **TaskManagement.Infrastructure** — реализации: EF Core (`EfTaskRepository`, `EfOutboxRepository` с `FOR UPDATE SKIP LOCKED`), надёжный `RabbitMqPublisher`, HTTP-клиент `SyncEventClient`, EF-миграции.
- **TaskManagement.Api** — контроллеры, DataAnnotations-валидация, глобальный обработчик исключений (ProblemDetails), healthchecks, OpenTelemetry.
- **TaskEventsListener** — отдельный сервис: REST endpoint для синхронных уведомлений + RabbitMQ consumer (manual ack, авто-reconnect), ограниченный in-memory EventStore (max 1000 событий).
- **TaskManagement.Tests** — 31 unit-тест без внешних зависимостей: `TaskService` (CRUD, частичные обновления, отказные сценарии доставки), `OutboxDispatcher` (гарантированная доставка и ретраи), сериализация payload события, `EventStore` слушателя (лимит памяти и потокобезопасность), контракты API (валидационные атрибуты и маппинг DTO).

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
6. **Синхронный канал не блокирует ответ пользователя.** Уведомление слушателю уходит в фон:
   при недоступном слушателе API отвечает за миллисекунды, а не ждёт все retry до таймаута
   (`StandardResilienceHandler`, exponential backoff, таймаут HttpClient 10 с). Завершение
   фоновых уведомлений обрабатывается при graceful shutdown.
7. **Отказ delivery не влияет на бизнес-операцию.** Если RabbitMQ или слушатель недоступны,
   запрос пользователя всё равно завершается успехом — событие ждёт своей очереди в outbox.
8. **EF-миграции вместо EnsureCreated.** Схема БД версионируется (`Database.Migrate()` при старте).
9. **Healthchecks** `/health`: API проверяет доступность PostgreSQL, слушатель — состояние RabbitMQ.
10. **Observability**: structured logging в обоих сервисах, OpenTelemetry-трассировки с именем сервиса.

### Как это проверено

| Пункт | Unit-тесты | Живой прогон (docker) |
|---|---|---|
| 1. Transactional outbox | `TaskServiceTests` | TC-7 |
| 2. Гарантированная доставка (at-least-once) | `OutboxDispatcherTests` | TC-7, TC-8 |
| 3. Отсутствие дублей при healthy-брокере | `OutboxDispatcherTests` | TC-5 |
| 4. Резильентный RabbitMQ-клиент | — | TC-7 |
| 5. Consumer с manual ack / reconnect | — | TC-7, TC-8 |
| 6. Sync-канал не блокирует ответ | `TaskServiceTests` | TC-8 |
| 7. Отказ delivery не влияет на операцию | `TaskServiceTests` | TC-7, TC-8 |
| 8. EF-миграции | — | TC-1 (старт с чистой БД) |
| 9. Healthchecks | — | все TC |
| 10. Observability | — | логи контейнеров |

Пункты, отмеченные «—» в колонке unit-тестов, невозможно проверить без реальной
PostgreSQL/RabbitMQ (требуется Testcontainers): там проверяется фактическое поведение
`FOR UPDATE SKIP LOCKED` под конкуренцией, publisher confirms и manual ack. Сейчас они
подтверждены живым прогоном TC-7 и TC-8.

## Локальный запуск без Docker

1. Поднять PostgreSQL и RabbitMQ любым удобным способом (или `docker compose up -d postgres rabbitmq`).
2. `dotnet run --project TaskEventsListener`
3. `dotnet run --project TaskManagement.Api` (миграции применятся автоматически)

Все тест-кейсы ниже можно выполнять на запущенных сервисах. Тесты: `dotnet test`.