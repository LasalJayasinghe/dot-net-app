using dotnetApp.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace dotnetApp.Tests;

public class ModelSnapshotTests
{
    /// <summary>
    /// The startup migration refuses to run when the model has changes no migration covers, so every
    /// entity change must come with a migration and an updated snapshot. No database is needed.
    /// </summary>
    [Fact]
    public void Migrations_cover_every_model_change()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseMySql("Server=localhost;Database=none;User=none;Password=none", new MySqlServerVersion(new Version(8, 4, 0)))
            .Options;
        using var db = new AppDbContext(options);
        Assert.False(db.Database.HasPendingModelChanges(), "The model has changes that no migration covers.");
    }
}
