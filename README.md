# Task Management Service

Backend-сервис для управления задачами + сервис-слушатель событий.
Стек: .NET 8, ASP.NET Core, EF Core + PostgreSQL, RabbitMQ, OpenTelemetry, Docker.

## Запуск через Docker (рекомендуется)

Требуется только Docker Desktop.

    docker compose up --build

После старта:
- Swagger API:         http://localhost:8080/swagger
- Слушатель событий:   http://localhost:8081/api/task-events
- RabbitMQ Management: http://localhost:15672  (guest / guest)

## Пример работы

    # создать задачу
    curl -X POST http://localhost:8080/api/tasks -H "Content-Type: application/json" -d "{\"title\":\"Купить хлеб\",\"description\":\"Утром\"}"

    # получить все задачи
    curl http://localhost:8080/api/tasks

    # изменить статус (1 = InProgress, 2 = Done)
    curl -X PUT http://localhost:8080/api/tasks/<id> -H "Content-Type: application/json" -d "{\"status\":1}"

    # удалить
    curl -X DELETE http://localhost:8080/api/tasks/<id>

    # посмотреть, что получил слушатель
    curl http://localhost:8081/api/task-events

## Локальный запуск (без Docker)

1. Поднять PostgreSQL и RabbitMQ.
2. `dotnet run --project TaskEventsListener`
3. `dotnet run --project TaskManagement.Api`
4. Открыть http://localhost:8080/swagger

## Тесты

    dotnet test

## Архитектура

- **TaskManagement.Domain** — сущности, не зависит ни от чего.
- **TaskManagement.Application** — интерфейсы и бизнес-логика (`TaskService`).
- **TaskManagement.Infrastructure** — реализации: EF Core, RabbitMQ, HTTP-клиент.
- **TaskManagement.Api** — веб-API (контроллеры).
- **TaskEventsListener** — отдельный сервис: принимает события по HTTP и из RabbitMQ, пишет в лог.
- **TaskManagement.Tests** — unit-тесты.

## Синхронное и асинхронное взаимодействие

При создании/обновлении/удалении задачи API:
1. Публикует событие в RabbitMQ (очередь `task-events`).
2. Синхронно шлёт POST на `/api/task-events` слушателя.

Слушатель логирует оба канала.
