using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using Application.DTOs;
using Application.Interfaces;
using Application.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Services.BambuLab;

/// <summary>
/// HA-style Bambu cloud task lookup (<c>/v1/user-service/my/tasks</c>).
/// Parses <c>weight</c> + <c>amsDetailMapping</c> and returns per-tray grams for PrintJobs.
/// Uses process-wide cache/rate-limits so MQTT (new scope per message) cannot hammer Cloudflare.
/// </summary>
public class BambuCloudTaskService(
    IDataProtectionProvider dataProtectionProvider,
    ILogger<BambuCloudTaskService> logger) : IBambuCloudTaskService
{
    private static readonly TimeSpan SuccessCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinIntervalPerSerial = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(45);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();
    private static readonly ConcurrentDictionary<string, DateTime> NextAllowedUtc = new();
    private static DateTime BackoffUntilUtc = DateTime.MinValue;

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector("SpoolHub.CloudPassword");

    private sealed record CacheEntry(BambuTaskFilamentUsage Usage, DateTime ExpiresUtc);

    public async Task<float?> GetLastTaskGramsAsync(string serialNumber, string encryptedToken, string? taskId, string? expectedTitle, CancellationToken ct = default)
    {
        var usage = await GetLastTaskUsageAsync(serialNumber, encryptedToken, taskId, expectedTitle, ct);
        return usage?.TotalGrams;
    }

    public Task<BambuTaskFilamentUsage?> GetLastTaskUsageAsync(
        string serialNumber, string encryptedToken, string? taskId, string? expectedTitle, CancellationToken ct = default)
        => FindTaskUsageAsync(serialNumber, encryptedToken, taskId, expectedTitle, finishedOnly: true, ct);

    public Task<BambuTaskFilamentUsage?> GetActiveTaskUsageAsync(
        string serialNumber, string encryptedToken, string? taskId, string? expectedTitle, CancellationToken ct = default)
        => FindTaskUsageAsync(serialNumber, encryptedToken, taskId, expectedTitle, finishedOnly: false, ct);

    private async Task<BambuTaskFilamentUsage?> FindTaskUsageAsync(
        string serialNumber,
        string encryptedToken,
        string? taskId,
        string? expectedTitle,
        bool finishedOnly,
        CancellationToken ct)
    {
        var cacheKey = $"{serialNumber}|{(finishedOnly ? "fin" : "act")}|{taskId ?? "-"}";
        if (Cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
            return cached.Usage;

        // Also accept a successful cache entry for the same serial+task under the other mode.
        if (taskId is not null)
        {
            foreach (var mode in new[] { "act", "fin" })
            {
                var alt = $"{serialNumber}|{mode}|{taskId}";
                if (Cache.TryGetValue(alt, out var hit) && hit.ExpiresUtc > DateTime.UtcNow)
                    return hit.Usage;
            }
        }

        if (DateTime.UtcNow < BackoffUntilUtc)
        {
            logger.LogDebug("Skipping Bambu cloud task API for {Serial} — error backoff until {Until:u}",
                serialNumber, BackoffUntilUtc);
            return null;
        }

        if (NextAllowedUtc.TryGetValue(serialNumber, out var next) && DateTime.UtcNow < next)
        {
            logger.LogDebug("Skipping Bambu cloud task API for {Serial} — min interval until {Until:u}",
                serialNumber, next);
            return null;
        }

        string token;
        try
        {
            token = _protector.Unprotect(encryptedToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not decrypt cloud token for {Serial}: {Message}", serialNumber, ex.Message);
            return null;
        }

        NextAllowedUtc[serialNumber] = DateTime.UtcNow.Add(MinIntervalPerSerial);

        try
        {
            using var http = BuildClient(token);
            var response = await http.GetAsync("/v1/user-service/my/tasks?limit=20", ct);

            if ((int)response.StatusCode is 403 or 429)
            {
                BackoffUntilUtc = DateTime.UtcNow.Add(ErrorBackoff);
                logger.LogWarning(
                    "Bambu cloud task API {Status} for {Serial} — backing off {Seconds}s",
                    response.StatusCode, serialNumber, ErrorBackoff.TotalSeconds);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Bambu cloud task API returned {Status} for {Serial}", response.StatusCode, serialNumber);
                return null;
            }

            BackoffUntilUtc = DateTime.MinValue;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            if (!doc.RootElement.TryGetProperty("hits", out var hits) &&
                !doc.RootElement.TryGetProperty("tasks", out hits))
            {
                logger.LogWarning("Bambu cloud task API returned no hits/tasks for {Serial}", serialNumber);
                return null;
            }

            BambuTaskFilamentUsage? byTaskId = null;
            BambuTaskFilamentUsage? byTitle = null;
            BambuTaskFilamentUsage? byDeviceActive = null;
            BambuTaskFilamentUsage? byDeviceLatest = null;
            var deviceTaskCount = 0;

            foreach (var task in hits.EnumerateArray())
            {
                var deviceId = task.TryGetProperty("deviceId", out var devEl) ? devEl.GetString() : null;
                if (!string.IsNullOrEmpty(deviceId)
                    && !string.Equals(deviceId, serialNumber, StringComparison.OrdinalIgnoreCase))
                    continue;

                deviceTaskCount++;

                var status = ReadTaskStatus(task);
                var isActiveStatus = status is 0 or 1;
                var isFinishedStatus = status == 2;

                var usage = TryReadTaskUsage(task);
                var tid = ReadTaskId(task);
                var title = task.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;

                logger.LogInformation(
                    "Cloud task candidate: id={Id} status={Status} title='{Title}' weight={Weight} trays={Trays} device={Device}",
                    tid, status, title,
                    usage?.TotalGrams ?? 0,
                    usage?.TrayGramsByIndex.Count ?? 0,
                    deviceId);

                if (taskId != null
                    && tid != null
                    && string.Equals(tid, taskId, StringComparison.OrdinalIgnoreCase)
                    && usage is not null)
                    byTaskId ??= usage;

                if (usage is null) continue;

                if (expectedTitle != null && MqttMessageProcessor.PrintTitlesMatch(title, expectedTitle))
                {
                    if (finishedOnly ? isFinishedStatus : true)
                        byTitle ??= usage;
                }

                byDeviceLatest ??= usage;

                if (!finishedOnly && isActiveStatus)
                    byDeviceActive ??= usage;
                else if (finishedOnly && isFinishedStatus)
                    byDeviceActive ??= usage;
            }

            // Never mix tray maps across different cloud tasks.
            BambuTaskFilamentUsage? chosen = byTaskId
                ?? byTitle
                ?? byDeviceActive
                ?? (finishedOnly ? null : byDeviceLatest);

            if (chosen is null)
            {
                logger.LogWarning(
                    "No matching {Mode} task in cloud API for {Serial} (deviceTasks={Count}), taskId='{TaskId}', title='{Title}'",
                    finishedOnly ? "finished" : "active", serialNumber, deviceTaskCount, taskId, expectedTitle);
                return null;
            }

            logger.LogInformation(
                "Cloud task API ({Mode}): matched {Weight:F1}g across {TrayCount} tray(s) for printer {Serial}",
                finishedOnly ? "finished" : "active",
                chosen.TotalGrams, chosen.TrayGramsByIndex.Count, serialNumber);

            Cache[cacheKey] = new CacheEntry(chosen, DateTime.UtcNow.Add(SuccessCacheTtl));
            if (taskId is not null)
                Cache[$"{serialNumber}|{(finishedOnly ? "fin" : "act")}|{taskId}"] = Cache[cacheKey];

            return chosen;
        }
        catch (Exception ex)
        {
            BackoffUntilUtc = DateTime.UtcNow.Add(ErrorBackoff);
            logger.LogWarning("Bambu cloud task API error for {Serial}: {Message}", serialNumber, ex.Message);
            return null;
        }
    }

    private static HttpClient BuildClient(string token)
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.bambulab.com") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "bambu_network_agent/01.09.05.01");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-BBL-Client-Name", "OrcaSlicer");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-BBL-Client-Type", "slicer");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-BBL-Client-Version", "01.09.05.51");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-BBL-Language", "en-US");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-BBL-OS-Type", "linux");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-BBL-Agent-Version", "01.09.05.01");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    private static int ReadTaskStatus(JsonElement task)
    {
        if (!task.TryGetProperty("status", out var statusEl)) return 0;
        if (statusEl.ValueKind == JsonValueKind.Number && statusEl.TryGetInt32(out var n)) return n;
        if (statusEl.ValueKind == JsonValueKind.String
            && int.TryParse(statusEl.GetString(), out var s)) return s;
        return 0;
    }

    private static string? ReadTaskId(JsonElement task)
    {
        if (!task.TryGetProperty("id", out var tidEl)) return null;
        return tidEl.ValueKind == JsonValueKind.Number
            ? tidEl.GetInt64().ToString()
            : tidEl.GetString();
    }

    private static BambuTaskFilamentUsage? TryReadTaskUsage(JsonElement task)
    {
        float weight = 0;
        if (task.TryGetProperty("weight", out var weightEl))
        {
            if (weightEl.ValueKind == JsonValueKind.Number)
                weight = weightEl.GetSingle();
            else if (weightEl.ValueKind == JsonValueKind.String)
                float.TryParse(weightEl.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out weight);
        }

        var trayGrams = BambuAmsDetailMapping.ParseTrayGrams(task);
        if (weight <= 0 && trayGrams.Count > 0)
            weight = trayGrams.Values.Sum();
        if (weight <= 0) return null;

        return new BambuTaskFilamentUsage(weight, trayGrams);
    }

    public async Task<string?> GetActiveTaskIdAsync(string serialNumber, string encryptedToken, CancellationToken ct = default)
    {
        string token;
        try { token = _protector.Unprotect(encryptedToken); }
        catch { return null; }

        try
        {
            using var http = BuildClient(token);
            var response = await http.GetAsync("/v1/user-service/my/tasks?limit=5", ct);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("hits", out var hits) &&
                !doc.RootElement.TryGetProperty("tasks", out hits))
                return null;

            foreach (var task in hits.EnumerateArray())
            {
                var deviceId = task.TryGetProperty("deviceId", out var devEl) ? devEl.GetString() : null;
                if (!string.Equals(deviceId, serialNumber, StringComparison.OrdinalIgnoreCase)) continue;
                var tid = ReadTaskId(task);
                if (!string.IsNullOrEmpty(tid) && tid != "0")
                    return tid;
            }
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Bambu cloud task API error fetching active task for {Serial}: {Message}", serialNumber, ex.Message);
            return null;
        }
    }

    public async Task<string?> GetActiveTaskTitleAsync(string serialNumber, string encryptedToken, CancellationToken ct = default)
    {
        string token;
        try { token = _protector.Unprotect(encryptedToken); }
        catch { return null; }

        try
        {
            using var http = BuildClient(token);
            var response = await http.GetAsync("/v1/user-service/my/tasks?limit=5", ct);
            if (!response.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("hits", out var hits) &&
                !doc.RootElement.TryGetProperty("tasks", out hits))
                return null;

            foreach (var task in hits.EnumerateArray())
            {
                var deviceId = task.TryGetProperty("deviceId", out var devEl) ? devEl.GetString() : null;
                if (!string.Equals(deviceId, serialNumber, StringComparison.OrdinalIgnoreCase)) continue;
                var status = ReadTaskStatus(task);
                if (status is not 0 and not 1) continue;
                var title = task.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
                if (!string.IsNullOrEmpty(title)) return title;
            }
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Bambu cloud task API error fetching title for {Serial}: {Message}", serialNumber, ex.Message);
            return null;
        }
    }
}
