using Microsoft.EntityFrameworkCore;
using TaskManagement.Application;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

/// <summary>Контекст БД приложения (PostgreSQL).</summary>
public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    /// <summary>Задачи пользователей.</summary>
    public DbSet<TaskItem> Tasks => Set<TaskItem>();

    /// <summary>Недоставленные события (transactional outbox).</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var e = modelBuilder.Entity<TaskItem>();

        e.ToTable("Tasks");
        e.HasKey(x => x.Id);

        e.Property(x => x.Title)
            .HasMaxLength(200)
            .IsRequired();

        e.Property(x => x.Description)
            .HasMaxLength(2000);

        e.Property(x => x.Status)
            .HasConversion<string>()
            .HasMaxLength(32);

        e.Property(x => x.CreatedAt).IsRequired();
        e.Property(x => x.UpdatedAt).IsRequired();

        modelBuilder.Entity<OutboxMessage>(o =>
        {
            o.ToTable("OutboxMessages");
            o.HasKey(x => x.Id);
            o.Property(x => x.Payload).IsRequired();
            o.Property(x => x.EventType).HasMaxLength(32).IsRequired();
            o.Property(x => x.CreatedAt).IsRequired();

            o.HasIndex(x => x.DeliveredAt);
        });
    }
}