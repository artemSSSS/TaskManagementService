using Microsoft.EntityFrameworkCore;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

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

    public Task SaveChangesAsync(CancellationToken ct) => _db.SaveChangesAsync(ct);
}
