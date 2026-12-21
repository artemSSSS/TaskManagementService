using Microsoft.EntityFrameworkCore;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>EF Core implementation of the task repository.</summary>
public sealed class EfTaskRepository : ITaskRepository
{
    private readonly AppDbContext _db;

    public EfTaskRepository(AppDbContext db) => _db = db;

    public Task<TaskItem?> GetByIdAsync(Guid id, CancellationToken ct) =>
        _db.Tasks.FirstOrDefaultAsync(x => x.Id == id, ct);

    public async Task<PagedResult<TaskItem>> GetPageAsync(int offset, int limit, CancellationToken ct)
    {
        // Two queries over the same ordered set: the page (bounded) and the total
        // for the client's pagination UI. Both use the index on CreatedAt.
        //
        // Newest first: page 1 shows the most recently created tasks, which is what a
        // task list wants — with an ascending order a client would have to page to the
        // very end to see anything recent.
        //
        // CreatedAt alone is not a total order: tasks created in the same instant tie,
        // and PostgreSQL does not guarantee a stable order for ties across separate
        // queries — so Skip/Take paging could drop or duplicate rows between pages.
        // Id is the tiebreaker, making the order deterministic and stable.
        var total = await _db.Tasks.CountAsync(ct);
        var items = await _db.Tasks
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);

        return new PagedResult<TaskItem>(items, total);
    }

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

    /// <summary>
    /// Saves changes, translating persistence concurrency conflicts into the
    /// application-level <see cref="TaskConflictException"/>, so that business
    /// logic does not depend on EF Core types.
    /// </summary>
    public async Task SaveChangesAsync(CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // The row was changed or removed by a concurrent request after it was
            // loaded. The implicit transaction is rolled back and nothing is
            // persisted; clear the change tracker so no part of this unit of work
            // (e.g. the outbox row) can be committed by a later save.
            _db.ChangeTracker.Clear();
            throw new TaskConflictException(
                "The task was modified concurrently; the operation was not applied.", ex);
        }
    }
}

/// <summary>
/// Outbox repository for the background dispatcher. Dequeuing uses raw SQL
/// with FOR UPDATE SKIP LOCKED (PostgreSQL): locked messages are never dequeued
/// in parallel, so the dispatcher never duplicates TaskService's fast publish.
/// </summary>
public sealed class EfOutboxRepository : IOutboxRepository
{
    private readonly AppDbContext _db;

    public EfOutboxRepository(AppDbContext db) => _db = db;

    public async Task<IReadOnlyList<OutboxMessage>> DequeueUndeliveredAsync(int batch, CancellationToken ct)
    {
        // Atomically mark the selection as in-flight and fetch it in a single SQL statement.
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
