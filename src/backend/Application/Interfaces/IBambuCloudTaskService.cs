using Application.DTOs;

namespace Application.Interfaces;

public interface IBambuCloudTaskService
{
    Task<float?> GetLastTaskGramsAsync(string serialNumber, string encryptedToken, string? taskId, string? expectedTitle, CancellationToken ct = default);

    Task<BambuTaskFilamentUsage?> GetLastTaskUsageAsync(
        string serialNumber,
        string encryptedToken,
        string? taskId,
        string? expectedTitle,
        CancellationToken ct = default);

    /// <summary>
    /// Planned usage for an in-progress cloud task (status created/running), including
    /// <c>amsDetailMapping</c> when present — same source HA uses for print_weight mid-print.
    /// </summary>
    Task<BambuTaskFilamentUsage?> GetActiveTaskUsageAsync(
        string serialNumber,
        string encryptedToken,
        string? taskId,
        string? expectedTitle,
        CancellationToken ct = default);

    Task<string?> GetActiveTaskIdAsync(string serialNumber, string encryptedToken, CancellationToken ct = default);
    Task<string?> GetActiveTaskTitleAsync(string serialNumber, string encryptedToken, CancellationToken ct = default);
}
