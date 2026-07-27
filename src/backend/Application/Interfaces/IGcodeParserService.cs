using Application.DTOs;

namespace Application.Interfaces;

public interface IGcodeParserService
{
    float? ParseFilamentUsedMm(byte[] fileBytes, string fileName);

    /// <summary>
    /// Parses <c>Metadata/slice_info.config</c> from a 3MF and maps each filament's
    /// <c>used_g</c> onto AMS trays using MQTT <c>ams_mapping</c> (same as ha-bambulab).
    /// </summary>
    SliceInfoFilamentUsage? ParseSliceInfoFilamentUsage(byte[] threeMfBytes, IReadOnlyList<int> amsMapping);
}
