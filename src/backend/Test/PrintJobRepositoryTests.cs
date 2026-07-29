using Domain.Models;
using Infrastructure.Data;
using Infrastructure.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Test;

/// <summary>
/// Reproduces the MQTT SyncActiveTrays crash: Create job, add new Filaments on the
/// tracked entity, UpdateAsync — blanket DbSet.Update() marks new rows Modified.
/// </summary>
public class PrintJobRepositoryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly FilamentDbContext _db;
    private readonly PrintJobRepository _repo;

    public PrintJobRepositoryTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<FilamentDbContext>()
            .UseSqlite(_connection)
            .Options;
        _db = new FilamentDbContext(options);
        _db.Database.EnsureCreated();
        _repo = new PrintJobRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task UpdateAsync_after_create_adding_filaments_does_not_throw()
    {
        var printerId = Guid.NewGuid();
        _db.Printers.Add(new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Brand = "Bambu Lab",
            Model = "A1",
            IpAddress = "127.0.0.1",
            AccessCode = "x",
            SerialNumber = "SN",
            CreatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        var job = await _repo.CreateAsync(new PrintJob
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            Status = PrintJobStatus.Running,
            StartedAt = DateTime.UtcNow,
            LastUpdatedAt = DateTime.UtcNow,
            Source = "mqtt",
            TaskId = "1122394253",
        });

        job.Tray1Active = true;
        job.Tray4Active = true;
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = job.Id,
            SlotIndex = 0,
            Material = "PLA",
            ColorHex = "#FFFFFFFF",
            GramsUsed = 0,
        });
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = job.Id,
            SlotIndex = 3,
            Material = "PETG",
            ColorHex = "#000000FF",
            GramsUsed = 0,
        });

        var saved = await _repo.UpdateAsync(job);

        Assert.True(saved.Tray1Active);
        Assert.True(saved.Tray4Active);
        Assert.Equal(2, await _db.PrintJobFilaments.CountAsync(f => f.PrintJobId == job.Id));
    }

    [Fact]
    public async Task UpdateAsync_replacing_filaments_on_tracked_job_succeeds()
    {
        var printerId = Guid.NewGuid();
        _db.Printers.Add(new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Brand = "Bambu Lab",
            Model = "A1",
            IpAddress = "127.0.0.1",
            AccessCode = "x",
            SerialNumber = "SN",
            CreatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        var job = await _repo.CreateAsync(new PrintJob
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            Status = PrintJobStatus.Running,
            StartedAt = DateTime.UtcNow,
            LastUpdatedAt = DateTime.UtcNow,
            Source = "mqtt",
            Filaments =
            [
                new PrintJobFilament
                {
                    Id = Guid.NewGuid(),
                    SlotIndex = 0,
                    Material = "PLA",
                    GramsUsed = 1,
                },
            ],
        });

        // Same path as SyncActiveTraysOntoJobAsync
        var reloaded = await _repo.GetActiveByPrinterIdAsync(printerId);
        Assert.NotNull(reloaded);
        reloaded.Filaments.Clear();
        reloaded.Tray1Active = true;
        reloaded.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = reloaded.Id,
            SlotIndex = 0,
            Material = "PLA",
            GramsUsed = 12,
        });
        reloaded.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = reloaded.Id,
            SlotIndex = 3,
            Material = "PETG",
            GramsUsed = 150,
        });

        await _repo.UpdateAsync(reloaded);

        var filaments = await _db.PrintJobFilaments
            .Where(f => f.PrintJobId == job.Id)
            .OrderBy(f => f.SlotIndex)
            .ToListAsync();
        Assert.Equal(2, filaments.Count);
        Assert.Equal(12f, filaments[0].GramsUsed);
        Assert.Equal(150f, filaments[1].GramsUsed);
    }

    [Fact]
    public async Task UpdateAsync_concurrent_filament_replace_does_not_throw()
    {
        // Same race as MQTT + cloud backfill: two scopes both replace PrintJobFilaments.
        var printerId = Guid.NewGuid();
        _db.Printers.Add(new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Brand = "Bambu Lab",
            Model = "A1",
            IpAddress = "127.0.0.1",
            AccessCode = "x",
            SerialNumber = "SN",
            CreatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        var jobId = Guid.NewGuid();
        await _repo.CreateAsync(new PrintJob
        {
            Id = jobId,
            PrinterId = printerId,
            Status = PrintJobStatus.Running,
            StartedAt = DateTime.UtcNow,
            LastUpdatedAt = DateTime.UtcNow,
            Source = "mqtt",
            Filaments =
            [
                new PrintJobFilament
                {
                    Id = Guid.NewGuid(),
                    SlotIndex = 0,
                    Material = "PLA",
                    GramsUsed = 1,
                },
            ],
        });

        var options = new DbContextOptionsBuilder<FilamentDbContext>()
            .UseSqlite(_connection)
            .Options;

        async Task ApplyEstimateAsync(float grams)
        {
            await using var db = new FilamentDbContext(options);
            var repo = new PrintJobRepository(db);
            var job = await repo.GetByIdAsync(jobId);
            Assert.NotNull(job);
            job.Tray1Active = true;
            job.Tray1Weight = grams;
            job.EstimatedGrams = grams;
            job.Filaments.Clear();
            job.Filaments.Add(new PrintJobFilament
            {
                Id = Guid.NewGuid(),
                PrintJobId = job.Id,
                SlotIndex = 0,
                Material = "PLA",
                GramsUsed = grams,
            });
            await repo.UpdateAsync(job);
        }

        await Task.WhenAll(ApplyEstimateAsync(0.33f), ApplyEstimateAsync(0.33f));

        _db.ChangeTracker.Clear();
        var filaments = await _db.PrintJobFilaments
            .Where(f => f.PrintJobId == jobId)
            .ToListAsync();
        Assert.Single(filaments);
        Assert.Equal(0.33f, filaments[0].GramsUsed);

        var saved = await _repo.GetByIdAsync(jobId);
        Assert.NotNull(saved);
        Assert.True(saved.Tray1Active);
        Assert.Equal(0.33f, saved.Tray1Weight);
    }
}
