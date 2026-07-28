using Domain.Models;
using Infrastructure.Data;
using Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Test;

public class SpoolRepositoryDeductWeightTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly FilamentDbContext _db;
    private readonly SpoolRepository _repo;

    public SpoolRepositoryDeductWeightTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<FilamentDbContext>()
            .UseSqlite(_connection)
            .Options;
        _db = new FilamentDbContext(options);
        _db.Database.EnsureCreated();
        _repo = new SpoolRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task DeductWeightAsync_subtracts_from_CurrentWeightG()
    {
        var spool = await _repo.CreateAsync(new Spool
        {
            Id = Guid.NewGuid(),
            Brand = "Bambu Lab",
            Material = "PLA",
            ColorName = "Red",
            ColorHex = "#FF0000",
            InitialWeightG = 1000,
            CurrentWeightG = 1000,
            CreatedAt = DateTime.UtcNow,
        });

        var updated = await _repo.DeductWeightAsync(spool.Id, 0.38f);

        Assert.NotNull(updated);
        Assert.True(Math.Abs(updated.CurrentWeightG - 999.62f) < 0.001f);

        _db.ChangeTracker.Clear();
        var reloaded = await _repo.GetByIdAsync(spool.Id);
        Assert.NotNull(reloaded);
        Assert.True(Math.Abs(reloaded.CurrentWeightG - 999.62f) < 0.001f);
    }

    [Fact]
    public async Task DeductWeightAsync_clamps_at_zero()
    {
        var spool = await _repo.CreateAsync(new Spool
        {
            Id = Guid.NewGuid(),
            Brand = "Bambu Lab",
            Material = "PLA",
            ColorName = "Black",
            ColorHex = "#000000",
            InitialWeightG = 1000,
            CurrentWeightG = 0.1f,
            CreatedAt = DateTime.UtcNow,
        });

        var updated = await _repo.DeductWeightAsync(spool.Id, 0.14f);

        Assert.NotNull(updated);
        Assert.Equal(0f, updated.CurrentWeightG);
    }
}
