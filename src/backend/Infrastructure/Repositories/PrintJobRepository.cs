using System.Collections.Concurrent;
using Application.Interfaces;
using Domain.Models;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Repositories;

public class PrintJobRepository(FilamentDbContext db) : IPrintJobRepository
{
    /// <summary>
    /// Serializes filament replace per job so concurrent MQTT + cloud-backfill cannot
    /// DELETE the same PrintJobFilament row twice (DbUpdateConcurrencyException).
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> JobLocks = new();

    public async Task<IEnumerable<PrintJob>> GetBySpoolIdAsync(Guid spoolId)
    {
        return await db.PrintJobs
            .Include(j => j.Spool)
            .Include(j => j.Printer)
            .Include(j => j.Filaments)
            .Where(j => j.SpoolId == spoolId
                        || j.Filaments.Any(f => f.SpoolId == spoolId))
            .OrderByDescending(j => j.StartedAt)
            .ToListAsync();
    }

    public async Task<IEnumerable<PrintJob>> GetByPrinterIdAsync(Guid printerId)
    {
        return await db.PrintJobs
            .Include(j => j.Spool)
            .Include(j => j.Filaments)
            .Where(j => j.PrinterId == printerId)
            .OrderByDescending(j => j.StartedAt)
            .ToListAsync();
    }

    public async Task<IEnumerable<PrintJob>> GetRecentAsync(int limit)
    {
        return await db.PrintJobs
            .Include(j => j.Spool)
            .Include(j => j.Printer)
            .Include(j => j.Filaments)
            .OrderByDescending(j => j.StartedAt)
            .Take(limit)
            .ToListAsync();
    }

    public async Task<IEnumerable<PrintJob>> GetRunningAsync()
    {
        return await db.PrintJobs
            .Where(j => j.Status == PrintJobStatus.Running || j.Status == PrintJobStatus.Paused)
            .ToListAsync();
    }

    public async Task<PrintJob?> GetRunningByPrinterIdAsync(Guid printerId)
    {
        return await db.PrintJobs
            .Where(j => j.PrinterId == printerId && j.Status == PrintJobStatus.Running)
            .OrderByDescending(j => j.StartedAt)
            .FirstOrDefaultAsync();
    }

    public async Task<PrintJob?> GetActiveByPrinterIdAsync(Guid printerId)
    {
        return await db.PrintJobs
            .Include(j => j.Filaments)
            .Where(j => j.PrinterId == printerId &&
                        (j.Status == PrintJobStatus.Running || j.Status == PrintJobStatus.Paused))
            .OrderByDescending(j => j.StartedAt)
            .FirstOrDefaultAsync();
    }

    public async Task<PrintJob?> GetByTaskIdAsync(string taskId)
    {
        return await db.PrintJobs
            .Include(j => j.Filaments)
            .Where(j => j.TaskId == taskId)
            .OrderByDescending(j => j.StartedAt)
            .FirstOrDefaultAsync();
    }

    public async Task<PrintJob?> GetByIdAsync(Guid id)
    {
        return await db.PrintJobs
            .Include(j => j.Printer)
            .Include(j => j.Spool)
            .Include(j => j.Filaments)
            .FirstOrDefaultAsync(j => j.Id == id);
    }

    public async Task<(IEnumerable<PrintJob> Jobs, int Total)> GetPagedAsync(
        int page, int limit,
        string? status = null,
        Guid? printerId = null,
        Guid? spoolId = null,
        string? search = null,
        string? sortBy = null)
    {
        var query = db.PrintJobs
            .Include(j => j.Printer)
            .Include(j => j.Spool)
            .Include(j => j.Filaments)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(status) &&
            Enum.TryParse<PrintJobStatus>(status, ignoreCase: true, out var parsedStatus))
            query = query.Where(j => j.Status == parsedStatus);

        if (printerId.HasValue)
            query = query.Where(j => j.PrinterId == printerId.Value);

        if (spoolId.HasValue)
            query = query.Where(j => j.SpoolId == spoolId.Value);

        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(j => j.PrintFileName != null &&
                                     j.PrintFileName.ToLower().Contains(search.ToLower()));

        var total = await query.CountAsync();

        query = sortBy switch
        {
            "duration"  => query.OrderByDescending(j => j.FinishedAt != null
                               ? (double?)(j.FinishedAt!.Value - j.StartedAt).TotalSeconds : null),
            "gramsUsed" => query.OrderByDescending(j => j.GramsUsed),
            _           => query.OrderByDescending(j => j.StartedAt),
        };

        var jobs = await query
            .Skip((page - 1) * limit)
            .Take(limit)
            .ToListAsync();

        return (jobs, total);
    }

    public async Task<PrintJob> CreateAsync(PrintJob printJob)
    {
        db.PrintJobs.Add(printJob);
        await db.SaveChangesAsync();
        return printJob;
    }

    public async Task<PrintJob> UpdateAsync(PrintJob printJob)
    {
        var gate = JobLocks.GetOrAdd(printJob.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            return await UpdateCoreAsync(printJob);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<PrintJob> UpdateCoreAsync(PrintJob printJob)
    {
        // Always reload + replace filaments. Tracked Clear()/Add can leave zero
        // PrintJobFilament rows after FINISH (icons then fall back to gray).
        var existing = await db.PrintJobs
            .Include(j => j.Filaments)
            .FirstOrDefaultAsync(j => j.Id == printJob.Id);

        if (existing is null)
        {
            db.PrintJobs.Add(printJob);
            await db.SaveChangesAsync();
            return printJob;
        }

        // Snapshot first: when printJob is already tracked, existing == printJob and
        // Clear() would empty the source collection before we re-add.
        // Always use fresh Ids so EF never treats a re-attached row as Modified/UPDATE
        // after ExecuteDelete removed (or never had) the prior row.
        var filamentSnapshot = printJob.Filaments.Select(f => new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = existing.Id,
            SpoolId = f.SpoolId,
            ColorName = f.ColorName,
            ColorHex = f.ColorHex,
            Material = f.Material,
            GramsUsed = f.GramsUsed,
            SlotIndex = f.SlotIndex,
        }).ToList();

        db.Entry(existing).CurrentValues.SetValues(printJob);

        // Callers often Clear() the collection first, which marks old rows Deleted in the
        // tracker. Detach every tracked filament for this job (any state), then bulk-delete
        // by PrintJobId so SaveChanges never DELETEs an already-gone row (MQTT race).
        foreach (var entry in db.ChangeTracker.Entries<PrintJobFilament>()
                     .Where(e => e.Entity.PrintJobId == existing.Id)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }

        existing.Filaments.Clear();

        await db.PrintJobFilaments
            .Where(f => f.PrintJobId == existing.Id)
            .ExecuteDeleteAsync();

        foreach (var row in filamentSnapshot)
        {
            existing.Filaments.Add(row);
            db.Entry(row).State = EntityState.Added;
        }

        await db.SaveChangesAsync();
        return existing;
    }

    public async Task<double> GetUsageSinceAsync(DateTime since)
    {
        return await db.PrintJobs
            .Where(j => j.GramsUsed > 0 && j.StartedAt >= since)
            .SumAsync(j => (double)j.GramsUsed);
    }
}
