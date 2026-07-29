namespace Application.DTOs;

/// <summary>
/// Filament usage for a finished Bambu cloud task (HA-compatible).
/// <see cref="TrayGramsByIndex"/> keys are 0-based AMS tray indexes (0–3 for AMS unit 0).
/// </summary>
public sealed record BambuTaskFilamentUsage(
    float TotalGrams,
    IReadOnlyDictionary<int, float> TrayGramsByIndex);
