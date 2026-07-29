using Domain.Models;

namespace Application.Interfaces;

public interface ISpoolRepository
{
    Task<IEnumerable<Spool>> GetAllAsync();
    Task<Spool?> GetByIdAsync(Guid id);
    Task<IEnumerable<Spool>> GetByIdsAsync(IEnumerable<Guid> ids);
    Task<Spool?> GetByBambuTagUidAsync(string bambuTagUid);
    Task<Spool?> GetActiveAsync();
    Task<Spool> CreateAsync(Spool spool);
    Task<Spool> UpdateAsync(Spool spool);
    /// <summary>
    /// Atomically subtract grams from <see cref="Spool.CurrentWeightG"/> (never below 0).
    /// Returns the updated spool, or null if the id was not found.
    /// </summary>
    Task<Spool?> DeductWeightAsync(Guid spoolId, float grams);
    Task SetActiveAsync(Guid spoolId, bool isActive, bool clearStockLocation = false, string? stockLocation = null);
    Task ArchiveAsync(Guid id);
    Task DeleteAsync(Guid id);
    Task<(int Added, int Removed)> GetMonthlyStatsAsync();
}
