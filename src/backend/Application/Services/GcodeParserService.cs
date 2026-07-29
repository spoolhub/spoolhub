using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Application.DTOs;
using Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Application.Services;

public class GcodeParserService(ILogger<GcodeParserService> logger) : IGcodeParserService
{
    private static readonly Regex FilamentMmRegex =
        new(@";\s*filament used \[mm\]\s*=\s*([\d.]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public float? ParseFilamentUsedMm(byte[] fileBytes, string fileName)
    {
        try
        {
            var gcodeText = fileName.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase)
                ? ExtractGcodeHeader(fileBytes)
                : Encoding.UTF8.GetString(fileBytes);

            return FindMm(gcodeText);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Gcode parse failed for '{File}': {Message}", fileName, ex.Message);
            return null;
        }
    }

    public SliceInfoFilamentUsage? ParseSliceInfoFilamentUsage(byte[] threeMfBytes, IReadOnlyList<int> amsMapping)
    {
        try
        {
            using var ms = new MemoryStream(threeMfBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

            var entry = zip.Entries.FirstOrDefault(e =>
                e.FullName.Equals("Metadata/slice_info.config", StringComparison.OrdinalIgnoreCase)
                || e.FullName.EndsWith("/slice_info.config", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                logger.LogDebug("No Metadata/slice_info.config inside 3MF");
                return null;
            }

            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            var plate = doc.Root?.Element("plate") ?? doc.Descendants("plate").FirstOrDefault();
            if (plate is null)
            {
                logger.LogDebug("slice_info.config has no <plate> element");
                return null;
            }

            float? plateWeight = null;
            foreach (var meta in plate.Elements("metadata"))
            {
                if (!string.Equals((string?)meta.Attribute("key"), "weight", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (float.TryParse((string?)meta.Attribute("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                    && w > 0)
                    plateWeight = w;
            }

            var trayGrams = new Dictionary<int, float>();
            foreach (var filament in plate.Elements("filament"))
            {
                if (!float.TryParse((string?)filament.Attribute("used_g"), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var usedG) || usedG <= 0)
                    continue;

                if (!int.TryParse((string?)filament.Attribute("id"), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var filamentId))
                    continue;

                // Filament IDs in slice_info are 1-based slicer indexes (same as HA).
                var filamentIndex = filamentId - 1;
                if (filamentIndex < 0 || filamentIndex >= amsMapping.Count)
                {
                    logger.LogDebug(
                        "slice_info filament id={Id} used_g={Grams}g has no ams_mapping entry (mapping length {Len})",
                        filamentId, usedG, amsMapping.Count);
                    continue;
                }

                var amsIndex = amsMapping[filamentIndex];
                // Only AMS unit 0 trays 0–3 are assigned in SpoolHub today.
                if (amsIndex is < 0 or > 3) continue;

                trayGrams[amsIndex] = trayGrams.GetValueOrDefault(amsIndex) + usedG;
            }

            if (plateWeight is null && trayGrams.Count > 0)
                plateWeight = trayGrams.Values.Sum();

            if (plateWeight is null && trayGrams.Count == 0)
                return null;

            logger.LogInformation(
                "slice_info: plate={Plate}g, trays=[{Trays}]",
                plateWeight,
                string.Join(", ", trayGrams.OrderBy(kv => kv.Key).Select(kv => $"tray{kv.Key + 1}={kv.Value:F2}g")));

            return new SliceInfoFilamentUsage(plateWeight, trayGrams);
        }
        catch (Exception ex)
        {
            logger.LogWarning("slice_info parse failed: {Message}", ex.Message);
            return null;
        }
    }

    private static string ExtractGcodeHeader(byte[] fileBytes)
    {
        using var ms = new MemoryStream(fileBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var entry = zip.Entries.FirstOrDefault(e =>
            e.FullName.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase));

        if (entry is null)
            throw new InvalidOperationException("No .gcode file inside .3mf archive");

        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        var sb = new StringBuilder();
        for (var i = 0; i < 300 && !reader.EndOfStream; i++)
            sb.AppendLine(reader.ReadLine());
        return sb.ToString();
    }

    private float? FindMm(string text)
    {
        var match = FilamentMmRegex.Match(text);
        if (!match.Success) return null;

        var raw = match.Groups[1].Value;
        if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var mm) && mm > 0)
            return mm;

        return null;
    }
}
