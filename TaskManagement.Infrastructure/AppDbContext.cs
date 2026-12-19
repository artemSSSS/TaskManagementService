using Microsoft.EntityFrameworkCore;
using TaskManagement.Domain;

namespace TaskManagement.Infrastructure;

public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<TaskItem> Tasks => Set<TaskItem>();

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
    }
}
