using Microsoft.EntityFrameworkCore;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>Реализация репозитория задач поверх EF Core.</summary>
public sealed class EfTaskRepository : ITaskRepository
{
    private readonly AppDbContext _db;

    public EfTaskRepository(AppDbContext db) => _db = db;

    public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
        _db.Tasks.FirstOrDefaultAsync(x => x.Id == id, ct);

    public async Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken ct) =>
        await _db.Tasks.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync(ct);

    public Task AddAsync(TaskItem task, CancellationToken ct) =>
        _db.Tasks.AddAsync(task, ct).AsTask();

        public void Delete(TaskItem task) => _db.Tasks.Remove(task);

        public void AddOutboxMessage(OutboxMessage message) => _db.OutboxMessages.Add(message);

    public void MarkOutboxDelivered(IEnumerable<OutboxMessage> messages)
    {
        var now = DateTime.UtcNow;
        foreach (var message in messages)
        {
            message.DeliveredAt = now;
        }
    }

    public Task SaveChangesAsync(CancellationToken ct) => _db.SaveChangesAsync(ct);
}

/// <summary>
/// Репозиторий outbox для фонового диспетчера. Выборка выполняется через сырой SQL
/// с FOR UPDATE SKIP LOCKED (PostgreSQL): заблокированные сообщения не выдаются
/// параллельно, поэтому диспетчер никогда не продублирует быструю публикацию TaskService.
/// </summary>
public sealed class EfOutboxRepository : IOutboxRepository
{
    private readonly AppDbContext _db;

    public EfOutboxRepository(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<OutboxMessage>> DequeueUndeliveredAsync(int batch, CancellationToken ct)
    {
        // Атомарно помечаем выборку в обработке и забираем её одним SQL-запросом.
        var rows = await _db.OutboxMessages
            .FromSqlInterpolated($"""
                UPDATE "OutboxMessages"
                SET "DeliveredAt" = {DateTime.UtcNow}
                WHERE "Id" IN (
                    SELECT "Id" FROM "OutboxMessages"
                    WHERE "DeliveredAt" IS NULL
                    ORDER BY "CreatedAt"
                    FOR UPDATE SKIP LOCKED
                    LIMIT {batch})
                RETURNING "Id", "Payload", "EventType", "CreatedAt", "DeliveredAt"
                """)
            .AsNoTracking()
            .ToListAsync(ct);

        await _db.SaveChangesAsync(ct);
        return rows;
    }

        public Task MarkUndeliveredAsync(IEnumerable<Guid> ids, CancellationToken ct) =>
        _db.OutboxMessages
            .Where(x => ids.Contains(x.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeliveredAt, (DateTime?)null), ct);
}
