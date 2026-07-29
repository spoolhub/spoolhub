namespace Application.DTOs;

/// <summary>
/// Filament usage parsed from a 3MF <c>Metadata/slice_info.config</c> (HA-compatible).
/// <see cref="TrayGramsByIndex"/> keys are 0-based AMS tray indexes after applying <c>ams_mapping</c>.
/// </summary>
public sealed record SliceInfoFilamentUsage(
    float? PlateWeightG,
    IReadOnlyDictionary<int, float> TrayGramsByIndex);
