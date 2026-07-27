using System.Globalization;
using System.Text.Json;

namespace Application.Services;

/// <summary>
/// Parses Bambu cloud <c>amsDetailMapping</c> the same way HA does for print_weight.
/// </summary>
public static class BambuAmsDetailMapping
{
    /// <summary>
    /// Returns tray index → grams. AMS slots are 0–3 (or 1–4 remapped). External Extra is 254.
    /// </summary>
    public static Dictionary<int, float> ParseTrayGrams(JsonElement task)
    {
        var trayGrams = new Dictionary<int, float>();
        if (!task.TryGetProperty("amsDetailMapping", out var mappingEl)
            || mappingEl.ValueKind != JsonValueKind.Array)
            return trayGrams;

        var raw = new List<(int Ams, float Grams)>();
        foreach (var entry in mappingEl.EnumerateArray())
        {
            if (!TryReadInt(entry, "ams", out var amsIndex)) continue;
            if (!TryReadFloat(entry, "weight", out var grams) || grams <= 0) continue;
            // 0–15 = AMS units; 254 = external / Extra spool
            if (amsIndex is < 0 or (> 15 and not 254)) continue;
            raw.Add((amsIndex, grams));
        }

        if (raw.Count == 0) return trayGrams;

        // Some cloud tasks use 1–4 for AMS Lite trays (UI numbers) instead of 0–3.
        // Ignore Extra (254) when deciding one-based vs zero-based.
        var amsOnly = raw.Where(x => x.Ams != 254).ToList();
        var oneBased = amsOnly.Count > 0
                       && amsOnly.All(x => x.Ams is >= 1 and <= 4)
                       && amsOnly.All(x => x.Ams != 0);

        foreach (var (ams, grams) in raw)
        {
            int trayIndex;
            if (ams == 254)
                trayIndex = 254;
            else if (oneBased)
                trayIndex = ams - 1;
            else if (ams <= 3)
                trayIndex = ams;
            else if (ams / 4 == 0)
                trayIndex = ams % 4;
            else
                continue; // multi-AMS unit beyond the first — not mapped yet

            trayGrams[trayIndex] = trayGrams.GetValueOrDefault(trayIndex) + grams;
        }

        return trayGrams;
    }

    private static bool TryReadInt(JsonElement obj, string prop, out int value)
    {
        value = -1;
        if (!obj.TryGetProperty(prop, out var el)) return false;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt32(out var n) => (value = n) is var _,
            JsonValueKind.String => int.TryParse(el.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value),
            _ => false
        };
    }

    private static bool TryReadFloat(JsonElement obj, string prop, out float value)
    {
        value = 0;
        if (!obj.TryGetProperty(prop, out var el)) return false;
        return el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetSingle(out var f) => (value = f) is var _,
            JsonValueKind.String => float.TryParse(el.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value),
            _ => false
        };
    }
}
