using System.Text.Json;
using System.Globalization;
using Application.DTOs;
using Application.Interfaces;
using Domain.Models;
using Microsoft.Extensions.Logging;

namespace Application.Services;

public class MqttMessageProcessor(
    ISpoolRepository spoolRepository,
    IPrintJobRepository printJobRepository,
    IPrinterRepository printerRepository,
    IPrinterStatusService statusService,
    IPrinterStatusPusher statusPusher,
    IActivityService activityService,
    IBambuFtpService ftpService,
    IGcodeParserService gcodeParser,
    IBambuCloudTaskService cloudTaskService,
    IAmsMqttSyncService amsMqttSyncService,
    ILogger<MqttMessageProcessor> logger) : IMqttMessageProcessor
{
    /// <summary>
    /// Background/HA-style poll: fill Tray*Active + Tray*Weight from cloud for jobs
    /// that still have empty gram columns (running, or recent failed without a plan).
    /// </summary>
    public async Task RefreshMissingCloudEstimatesAsync(CancellationToken ct = default)
    {
        var candidates = (await printJobRepository.GetRunningAsync()).ToList();
        // Also repair recent failed/cancelled rows that never got cloud trays written.
        var (recent, _) = await printJobRepository.GetPagedAsync(1, 15, sortBy: "startedAt_desc");
        foreach (var j in recent)
        {
            if (j.Status is PrintJobStatus.Failed or PrintJobStatus.Cancelled
                && (j.EstimatedGrams is null or <= 0 || string.IsNullOrEmpty(j.AmsMapping)
                    || !EnumerateActiveJobTrays(j).Any()))
                candidates.Add(j);
        }

        var seen = new HashSet<Guid>();
        foreach (var stub in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(stub.Id)) continue;

            var job = await printJobRepository.GetByIdAsync(stub.Id);
            if (job is null || job.FilamentDeducted) continue;
            if (job.EstimatedGrams is > 0
                && !string.IsNullOrEmpty(job.AmsMapping)
                && EnumerateActiveJobTrays(job).Any()
                && EnumerateActiveJobTrays(job).All(t => GetJobTrayWeight(job, t) is > 0))
                continue;

            var printer = await printerRepository.GetByIdAsync(job.PrinterId);
            if (printer is null || !printer.HasAms) continue;
            if (string.IsNullOrEmpty(printer.SerialNumber) || string.IsNullOrEmpty(printer.CloudToken))
                continue;

            logger.LogInformation(
                "Cloud estimate backfill for job {JobId} ({Status}) task {TaskId} on {Printer}",
                job.Id, job.Status, job.TaskId, printer.Name);

            if (job.Status is PrintJobStatus.Failed or PrintJobStatus.Cancelled)
                await EnsureFailedJobTraySnapshotAsync(job, printer, job.TaskId);
            else
                await TryPopulateEstimatedUsageAsync(job, job.PrinterId, fileName: null, mqttTaskId: job.TaskId);

            if (job.Status is PrintJobStatus.Failed or PrintJobStatus.Cancelled)
                await printJobRepository.UpdateAsync(job);
        }
    }

    public async Task ProcessAsync(string payload, Guid printerId)
    {
        if (string.IsNullOrEmpty(payload)) return;

        using var doc = JsonDocument.Parse(payload);

        // Handle get_version response — extract dev_name and update printer name if it's a fallback
        if (doc.RootElement.TryGetProperty("info", out var info))
        {
            if (info.TryGetProperty("dev_name", out var devNameEl))
            {
                var devName = devNameEl.GetString();
                if (!string.IsNullOrWhiteSpace(devName))
                    await TryUpdatePrinterNameAsync(printerId, devName);
            }
            return;
        }

        if (!doc.RootElement.TryGetProperty("print", out var print)) return;

        // Update printer name from push_status — Bambu LAN sends dev_name here, not in get_version
        if (print.TryGetProperty("dev_name", out var printDevNameEl))
        {
            var devName = printDevNameEl.GetString();
            if (!string.IsNullOrWhiteSpace(devName))
                await TryUpdatePrinterNameAsync(printerId, devName);
        }

        // Update the printer's real LAN IP when reported via cloud MQTT push_status
        if (print.TryGetProperty("dev_ip", out var ipEl))
        {
            var devIp = ipEl.GetString();
            logger.LogInformation("MQTT dev_ip received for printer {Id}: {Ip}", printerId, devIp);
            if (!string.IsNullOrEmpty(devIp) && statusService.TryUpdateIp(printerId, devIp))
            {
                var printerEntity = await printerRepository.GetByIdAsync(printerId);
                if (printerEntity != null && printerEntity.IpAddress != devIp)
                {
                    printerEntity.IpAddress = devIp;
                    await printerRepository.UpdateAsync(printerEntity);
                    logger.LogInformation("Updated printer {Name} LAN IP to {IP}", printerEntity.Name, devIp);
                }
            }
        }

        await amsMqttSyncService.SyncFromMqttAsync(printerId, print);

        var prev = statusService.GetStatus(printerId);

        var state = print.TryGetProperty("gcode_state", out var stateEl)
            ? stateEl.GetString() ?? prev?.GcodeState ?? "IDLE"
            : prev?.GcodeState ?? "IDLE";
        var subtaskName = print.TryGetProperty("subtask_name", out var nameEl) ? nameEl.GetString() : null;
        var gcodeFile   = print.TryGetProperty("gcode_file",   out var gcodeEl) ? gcodeEl.GetString() : null;
        var fileName    = ResolveFileName(subtaskName, gcodeFile);

        // If the filename is missing and we're running, try the Bambu cloud API
        if (fileName == null && state == "RUNNING")
        {
            try
            {
                var printer = await printerRepository.GetByIdAsync(printerId);
                if (printer?.SerialNumber != null && !string.IsNullOrEmpty(printer.CloudToken))
                {
                    var cloudName = await cloudTaskService.GetActiveTaskTitleAsync(
                        printer.SerialNumber, printer.CloudToken);
                    if (!string.IsNullOrEmpty(cloudName))
                    {
                        logger.LogInformation("MQTT: resolved missing filename from cloud API → '{Name}' for printer {Id}", cloudName, printerId);
                        fileName = cloudName;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug("MQTT: cloud API filename lookup failed for {Id}: {Message}", printerId, ex.Message);
            }

            // Still missing — ask the printer for a full status update via pushall
            if (fileName == null)
            {
                logger.LogInformation("MQTT: filename missing for printer {Id} — requesting pushall", printerId);
                statusService.RequestPushAll(printerId);
            }
        }

        var rawTaskId   = print.TryGetProperty("task_id",      out var tidEl)   ? tidEl.GetString()   : null;
        var mqttTaskId  = string.IsNullOrEmpty(rawTaskId) || rawTaskId == "0"  ? null : rawTaskId;

        var nozzle = print.TryGetProperty("nozzle_temper", out var nozzleEl)
            ? MathF.Round(nozzleEl.GetSingle()) : prev?.NozzleTempC ?? 0f;
        var bed = print.TryGetProperty("bed_temper", out var bedEl)
            ? MathF.Round(bedEl.GetSingle()) : prev?.BedTempC ?? 0f;

        logger.LogDebug("MQTT status — printer: {Id}, state: {State}, nozzle: {Nozzle}°C, bed: {Bed}°C",
            printerId, state, nozzle, bed);

        if (nozzle == 0 && bed == 0 && prev == null && state == "IDLE") return;

        var status = new PrinterStatus(
            GcodeState: state,
            ProgressPercent: print.TryGetProperty("mc_percent", out var pct) ? pct.GetInt32() : prev?.ProgressPercent ?? 0,
            RemainingMinutes: print.TryGetProperty("mc_remaining_time", out var rem) ? rem.GetInt32() : prev?.RemainingMinutes ?? 0,
            SubtaskName: fileName ?? prev?.SubtaskName,
            LayerNum: print.TryGetProperty("layer_num", out var layer) ? layer.GetInt32() : prev?.LayerNum ?? 0,
            TotalLayerNum: print.TryGetProperty("total_layer_num", out var totalLayer) ? totalLayer.GetInt32() : prev?.TotalLayerNum ?? 0,
            NozzleTempC: nozzle,
            BedTempC: bed,
            UpdatedAt: DateTime.UtcNow);

        statusService.UpdateStatus(printerId, status);
        await statusPusher.PushAsync(status);

        // Capture slicer→AMS tray mapping when present (sent once at print start; same as HA).
        // Memory cache for this process; also persisted onto the PrintJob row below.
        int[]? mqttAmsMapping = null;
        if (TryParseAmsMapping(print, out var amsMapping))
        {
            mqttAmsMapping = amsMapping;
            statusService.SaveAmsMapping(printerId, amsMapping);
        }

        var bestName = status.SubtaskName;
        var ftpBaseName = ResolveFtpFileName(bestName, gcodeFile);

        if (state == "RUNNING")
        {
            var (job, byTaskId) = await ResolveJobAsync(mqttTaskId, printerId);

            // Finished / Failed / Cancelled IDs are frozen forever — never update them again.
            // Duplicate RUNNING for that taskId is ignored; a real new print opens a new job id.
            if (job != null && IsFrozenJobStatus(job.Status))
            {
                if (prev?.GcodeState is "RUNNING" or "PAUSE")
                {
                    logger.LogDebug(
                        "RUNNING MQTT for frozen {Status} job {Id} — ignoring (id closed)",
                        job.Status, job.Id);
                    return;
                }

                logger.LogInformation(
                    "Printer RUNNING after frozen job {JobId} ({Status}) — opening a new job id",
                    job.Id, job.Status);
                job = null;
                byTaskId = false;
            }

            // Unknown = abandoned mid-print (restart / stale). Same taskId may resume that row.
            if (job is { Status: PrintJobStatus.Unknown })
            {
                logger.LogInformation(
                    "Reviving Unknown job {JobId} — MQTT RUNNING for task {TaskId}",
                    job.Id, mqttTaskId ?? "(none)");
                job.Status = PrintJobStatus.Running;
                job.FinishedAt = null;
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }

            if (job?.Status == PrintJobStatus.Paused)
            {
                // Resume: printer came back from pause
                job.Status = PrintJobStatus.Running;
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
                var resumePrinter = await printerRepository.GetByIdAsync(printerId);
                var resumeSpool = job.SpoolId.HasValue ? await spoolRepository.GetByIdAsync(job.SpoolId.Value) : null;
                await LogPrintTransitionAsync(printerId, "PrintResumed", "Resumed", "ti-player-play",
                    bestName ?? job.PrintFileName, await BuildPrintSnapshotAsync(resumePrinter, resumeSpool, printJobId: job.Id));
            }
            else if (job?.Status == PrintJobStatus.Running)
            {
                // Ongoing print — check for stale abandoned job (only when found by printer, not by exact taskId)
                if (!byTaskId)
                {
                    // Profile label → real gcode_file is the SAME print (Bambu often sends both).
                    // Cloud titles use "[Superseded] …" while MQTT uses "_Superseded_ …" — same print.
                    bool isDifferentFile = bestName != null && job.PrintFileName != null
                        && !PrintTitlesMatch(bestName, job.PrintFileName)
                        && !IsProfileLabel(job.PrintFileName)
                        && !IsProfileLabel(bestName);
                    bool isStale = (DateTime.UtcNow - job.StartedAt).TotalHours > 12;

                    if (isDifferentFile || isStale)
                    {
                        job.Status = PrintJobStatus.Unknown;
                        job.FinishedAt = DateTime.UtcNow;
                        job.LastUpdatedAt = DateTime.UtcNow;
                        await printJobRepository.UpdateAsync(job);
                        job = null;
                    }
                }

                if (job != null)
                {
                    // Backfill any missing fields in a single UPDATE
                    bool dirty = false;
                    bool fileNameJustLearned = false;

                    if (bestName != null
                        && (job.PrintFileName == null
                            || (IsProfileLabel(job.PrintFileName) && !IsProfileLabel(bestName))
                            || (PrintTitlesMatch(bestName, job.PrintFileName)
                                && !string.Equals(bestName, job.PrintFileName, StringComparison.OrdinalIgnoreCase))))
                    {
                        // Prefer MQTT subtask_name; unifies "[Superseded]" vs "_Superseded_".
                        job.PrintFileName = bestName;
                        fileNameJustLearned = true;
                        dirty = true;
                    }

                    if (ftpBaseName != null
                        && !IsProfileLabel(ftpBaseName)
                        && !string.Equals(job.GcodeFileName, ftpBaseName, StringComparison.OrdinalIgnoreCase))
                    {
                        job.GcodeFileName = ftpBaseName;
                        dirty = true;
                    }
                    else if (IsProfileLabel(job.GcodeFileName))
                    {
                        job.GcodeFileName = null;
                        dirty = true;
                    }

                    if (mqttAmsMapping is { Length: > 0 })
                    {
                        var serialized = SerializeAmsMapping(mqttAmsMapping);
                        if (job.AmsMapping != serialized)
                        {
                            job.AmsMapping = serialized;
                            dirty = true;
                        }
                    }

                    if (job.EstimatedFinishTime == null && status.RemainingMinutes > 0)
                    {
                        job.EstimatedFinishTime = status.RemainingMinutes;
                        dirty = true;
                    }

                    if (dirty)
                    {
                        job.LastUpdatedAt = DateTime.UtcNow;
                        await printJobRepository.UpdateAsync(job);
                        if (fileNameJustLearned && job.PrintFileName != null)
                            await activityService.TryBackfillDescriptionAsync(printerId, "PrintStarted", $"printing - {job.PrintFileName}");
                    }

                    // After a service restart, log PrintStarted so the user sees the reconnected card
                    if (prev?.GcodeState != "RUNNING")
                    {
                        logger.LogInformation("Print reconnected after restart — printer: {PrinterId}, job: {JobId}", printerId, job.Id);
                        var reconnectPrinter = await printerRepository.GetByIdAsync(printerId);
                        var reconnectSpool = job.SpoolId.HasValue ? await spoolRepository.GetByIdAsync(job.SpoolId.Value) : null;
                        await LogPrintTransitionAsync(printerId, "PrintStarted", "Started", "ti-printer",
                            bestName ?? job.PrintFileName, await BuildPrintSnapshotAsync(reconnectPrinter, reconnectSpool, status.RemainingMinutes, job.Id));
                    }
                }
            }

            // Create new job only when nothing active exists.
            // Hard guarantee: never open a second Running/Paused row for the same printer —
            // pause→resume and MQTT without task_id must keep the same PrintJob.Id.
            if (job == null)
            {
                job = await TryFindResumableUnknownJobAsync(printerId, mqttTaskId, bestName);
                if (job != null)
                {
                    logger.LogInformation(
                        "Reusing Unknown job {JobId} instead of creating a duplicate — task {TaskId}, file '{File}'",
                        job.Id, mqttTaskId ?? "(none)", bestName ?? "(none)");
                    job.Status = PrintJobStatus.Running;
                    job.FinishedAt = null;
                    if (!string.IsNullOrEmpty(mqttTaskId))
                        job.TaskId = mqttTaskId;
                    if (bestName != null)
                        job.PrintFileName = bestName;
                    job.LastUpdatedAt = DateTime.UtcNow;
                    await printJobRepository.UpdateAsync(job);
                }
            }

            if (job == null)
            {
                // Last check — another path may have left a Paused/Running job.
                var stillActive = await printJobRepository.GetActiveByPrinterIdAsync(printerId);
                if (stillActive != null)
                {
                    var priorStatus = stillActive.Status;
                    job = stillActive;
                    if (job.Status == PrintJobStatus.Paused)
                        job.Status = PrintJobStatus.Running;
                    if (!string.IsNullOrEmpty(mqttTaskId)
                        && (job.TaskId == null || job.TaskId == "0"))
                        job.TaskId = mqttTaskId;
                    job.FinishedAt = null;
                    job.LastUpdatedAt = DateTime.UtcNow;
                    await printJobRepository.UpdateAsync(job);
                    logger.LogInformation(
                        "Reusing active job {JobId} (was {Status}) — same id for this print session",
                        job.Id, priorStatus);
                }
            }

            if (job == null)
            {
                int? openTray = TryParseTrayNowIndex(print, out var ot) ? ot : null;
                job = await OpenPrintJobAsync(
                    printerId, bestName, mqttTaskId, status.RemainingMinutes, openTray,
                    ftpBaseName, mqttAmsMapping, print);
                statusService.ClearAmsTraysUsed(printerId);
                if (openTray is int trackedOpenTray)
                    statusService.TrackAmsTrayUsed(printerId, trackedOpenTray);
                // Keep ams_mapping if it arrived on this same message before job open.
                var amsSnapshot = ParseAmsRemain(printerId, print);
                if (amsSnapshot.Count > 0)
                    statusService.SaveAmsSnapshot(printerId, new AmsSnapshot(amsSnapshot, DateTime.UtcNow));
            }
            else if (mqttAmsMapping is { Length: > 0 } && string.IsNullOrEmpty(job.AmsMapping))
            {
                job.AmsMapping = SerializeAmsMapping(mqttAmsMapping);
                if (ftpBaseName != null) job.GcodeFileName ??= ftpBaseName;
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }

            // Track every AMS tray reported active during this print (Bambu-Run style).
            if (TryParseTrayNowIndex(print, out var trayNowIndex))
                statusService.TrackAmsTrayUsed(printerId, trayNowIndex);

            // Persist tray badges + planned grams onto PrintJob / PrintJobFilaments (DB).
            // Prefer the in-memory job we just revived/updated — ResolveJobAsync may miss it
            // when GetActiveByPrinterId still returns null right after an Unknown→Running flip.
            PrintJob? activeForEstimate = job is { Status: PrintJobStatus.Running or PrintJobStatus.Paused }
                ? job
                : null;
            if (activeForEstimate is null)
                (activeForEstimate, _) = await ResolveJobAsync(mqttTaskId, printerId);

            if (activeForEstimate is { Status: PrintJobStatus.Running or PrintJobStatus.Paused }
                && !activeForEstimate.FilamentDeducted)
            {
                // After restart, reload in-memory mapping cache from the DB row.
                var storedMapping = ParseStoredAmsMapping(activeForEstimate.AmsMapping);
                if (storedMapping.Count > 0 && statusService.GetAmsMapping(printerId).Count == 0)
                    statusService.SaveAmsMapping(printerId, storedMapping);

                // Never keep a slicer profile label as the FTP file name.
                if (IsProfileLabel(activeForEstimate.GcodeFileName))
                {
                    activeForEstimate.GcodeFileName = null;
                    activeForEstimate.LastUpdatedAt = DateTime.UtcNow;
                    await printJobRepository.UpdateAsync(activeForEstimate);
                }

                int? syncTray = TryParseTrayNowIndex(print, out var syncTrayNow) ? syncTrayNow : null;

                // Keep refreshing until we have HA-style cloud/slice plan on the job row:
                // EstimatedGrams + AmsMapping/tray weights so Tray*Active is persisted for the UI.
                var needsEstimate = activeForEstimate.EstimatedGrams is null
                    || string.IsNullOrEmpty(activeForEstimate.AmsMapping)
                    || !EnumerateActiveJobTrays(activeForEstimate).Any()
                    || EnumerateActiveJobTrays(activeForEstimate)
                        .Any(t => GetJobTrayWeight(activeForEstimate, t) is null or <= 0);

                if (needsEstimate)
                {
                    var ftpName = ftpBaseName
                                  ?? (IsProfileLabel(activeForEstimate.GcodeFileName)
                                      ? null
                                      : activeForEstimate.GcodeFileName)
                                  ?? ResolveFtpFileName(activeForEstimate.PrintFileName, gcodeFile);
                    if (ftpName is null
                        && string.IsNullOrEmpty(gcodeFile)
                        && string.IsNullOrEmpty(activeForEstimate.GcodeFileName)
                        && (activeForEstimate.PrintFileName is null || IsProfileLabel(activeForEstimate.PrintFileName)))
                    {
                        statusService.RequestPushAll(printerId);
                    }

                    await TryPopulateEstimatedUsageAsync(
                        activeForEstimate, printerId, ftpName, mqttTaskId);
                }

                // Sync after estimate so cloud T1/T3/T4 Active flags are not narrowed by tray_now alone.
                await SyncActiveTraysOntoJobAsync(activeForEstimate, printerId, syncTray, print);
            }

            return;
        }

        if (state == "PAUSE" && prev?.GcodeState != "PAUSE")
        {
            var (pauseJob, _) = await ResolveJobAsync(mqttTaskId, printerId);
            if (pauseJob != null && pauseJob.Status == PrintJobStatus.Running)
            {
                pauseJob.Status = PrintJobStatus.Paused;
                pauseJob.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(pauseJob);
            }
            var pausePrinter = await printerRepository.GetByIdAsync(printerId);
            Domain.Models.Spool? pauseSpool = null;
            if (pauseJob?.SpoolId is Guid pauseSpoolId)
                pauseSpool = await spoolRepository.GetByIdAsync(pauseSpoolId);
            await LogPrintTransitionAsync(printerId, "PrintPaused", "Paused", "ti-player-pause", bestName,
                await BuildPrintSnapshotAsync(pausePrinter, pauseSpool, status.RemainingMinutes, pauseJob?.Id));
            return;
        }

        // Terminal / stop states — Bambu often goes RUNNING→IDLE on cancel (HA treats IDLE
        // like finish/failed). CANCELLED is rare; FAILED is used for many aborts.
        // prev == null: after restart, IDLE + open job means the print already ended.
        // Do NOT treat IDLE after PAUSE as cancel — resume is PAUSE→RUNNING with the same id;
        // cancel-while-paused usually sends FAILED / CANCELLED.
        var prevState = prev?.GcodeState;
        var idleAfterActive = state == "IDLE"
            && (prevState is "RUNNING" or null);
        if (state is not ("FINISH" or "FAILED" or "CANCELLED") && !idleAfterActive)
            return;

        var closeState = idleAfterActive ? "CANCELLED" : state!;

        var (jobToClose, _) = await ResolveJobAsync(mqttTaskId, printerId);
        if (jobToClose == null || jobToClose.Status is not (PrintJobStatus.Running or PrintJobStatus.Paused))
        {
            logger.LogDebug("Terminal MQTT ({State}) for printer {PrinterId} but no active job found — ignoring", closeState, printerId);
            return;
        }

        if (idleAfterActive)
        {
            logger.LogInformation(
                "Printer {PrinterId} went IDLE after {Prev} — closing job {JobId} as cancelled",
                printerId, prevState, jobToClose.Id);
        }

        var amsRemain = ParseAmsRemain(printerId, print);

        float? grams = null;
        IReadOnlyList<AmsTrayDeduction>? trayDeductions = null;
        var printerForAms = await printerRepository.GetByIdAsync(printerId);
        if (printerForAms?.HasAms == true)
        {
            if (TryParseTrayNowIndex(print, out var finishTray))
                statusService.TrackAmsTrayUsed(printerId, finishTray);

            // Printers.TrayNSpoolId is the source of truth for which spool each tray deducts.
            // Filament rows are only a backup if MQTT cleared a tray link at FINISH.
            var traySpoolMap = CaptureTraySpoolMap(printerForAms, jobToClose);

            // Only lock in cloud/slice tray grams on a successful FINISH.
            // On FAILED/CANCELLED the plan is not "used" — ClearPredictedTrayUsage clears weights.
            var trayGrams = await TryResolveSlicerTrayGramsAsync(
                printerId, printerForAms, bestName ?? jobToClose.GcodeFileName, mqttTaskId,
                forActivePrint: false, jobToClose);

            // If cloud/FTP missed this print, use grams already stored on the PrintJob row
            // (Tray*Weight / filaments from mid-print estimate).
            if (trayGrams.Count == 0)
                trayGrams = CollectJobTrayGrams(jobToClose);

            if (closeState == "FINISH")
            {
                if (trayGrams.Count > 0)
                {
                    await ApplyEstimatedTrayGramsAsync(jobToClose, printerForAms, trayGrams, traySpoolMap);
                    trayDeductions = await BuildTrayDeductionsAsync(trayGrams, traySpoolMap);
                    // Activity / job total = planned tray sum. Never fall back to dumping the
                    // whole plate onto the primary spool when per-tray grams exist.
                    if (trayDeductions.Count > 0)
                        grams = trayDeductions.Sum(d => d.Grams);
                    else
                        grams = trayGrams.Values.Where(g => g > 0).Sum();
                }
                else
                {
                    // Fall back to AMS remain % deltas per tray.
                    trayDeductions = await TryResolveAmsTrayDeductionsAsync(printerId, printerForAms, amsRemain);
                    if (trayDeductions.Count > 0)
                        grams = trayDeductions.Sum(d => d.Grams);

                    // Fall back to total grams (cloud weight / FTP gcode mm) — single-spool only.
                    if (grams is null)
                        grams = await ResolveGramsAsync(printerId, bestName, mqttTaskId);
                }
            }
        }
        else if (closeState == "FINISH")
        {
            grams = await ResolveGramsAsync(printerId, bestName, mqttTaskId);
        }

        await ClosePrintJobAsync(jobToClose, printerId, closeState, grams, bestName, mqttTaskId, trayDeductions);

        // Clear the stored filename once the job ends so the next print starts clean
        var clearedStatus = status with { SubtaskName = null };
        statusService.UpdateStatus(printerId, clearedStatus);
        await statusPusher.PushAsync(clearedStatus);
        statusService.ClearAmsSnapshot(printerId);
        statusService.ClearAmsTraysUsed(printerId);
        statusService.ClearAmsMapping(printerId);
    }

    // ── Primary job resolution ───────────────────────────────────────────────────
    // One PrintJob.Id per print session:
    //   RUNNING / PAUSE  → same row (pause→resume never creates a new id)
    //   FINISH / FAILED / CANCELLED → final update, then that id is frozen
    // Lookup: cloud taskId first, else active Running/Paused for this printer.
    private async Task<(PrintJob? Job, bool FoundByTaskId)> ResolveJobAsync(string? taskId, Guid printerId)
    {
        PrintJob? byTaskId = null;
        if (!string.IsNullOrEmpty(taskId))
            byTaskId = await printJobRepository.GetByTaskIdAsync(taskId);

        var byPrinter = await printJobRepository.GetActiveByPrinterIdAsync(printerId);

        // Prefer the live Running/Paused row when taskId points at a frozen/closed job.
        if (byTaskId is not null
            && IsFrozenJobStatus(byTaskId.Status)
            && byPrinter is not null
            && byPrinter.Id != byTaskId.Id)
        {
            if (!string.IsNullOrEmpty(taskId)
                && (byPrinter.TaskId == null || byPrinter.TaskId == "0"))
            {
                byPrinter.TaskId = taskId;
                byPrinter.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(byPrinter);
            }
            return (byPrinter, false);
        }

        // Frozen ids are never returned for further updates (caller opens a new job instead).
        if (byTaskId is not null && IsFrozenJobStatus(byTaskId.Status))
            return (byTaskId, true); // caller decides: ignore echo vs open new id

        if (byTaskId != null)
            return (byTaskId, true);

        if (byPrinter != null)
        {
            if (!string.IsNullOrEmpty(taskId) && (byPrinter.TaskId == null || byPrinter.TaskId == "0"))
            {
                byPrinter.TaskId = taskId;
                byPrinter.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(byPrinter);
                logger.LogInformation("Associated taskId {TaskId} with existing job {JobId}", taskId, byPrinter.Id);
            }
            return (byPrinter, false);
        }

        return (null, false);
    }

    /// <summary>Finished / Failed / Cancelled — never mutate that PrintJob.Id again.</summary>
    private static bool IsFrozenJobStatus(PrintJobStatus status) =>
        status is PrintJobStatus.Finished or PrintJobStatus.Failed or PrintJobStatus.Cancelled;

    private static string? ResolveFileName(string? subtaskName, string? gcodeFile)
    {
        // Bambu sometimes sends the print-profile label (e.g. "0.2mm layer, 2 walls, 15% infill")
        // in subtask_name instead of the actual file name; gcode_file holds the real path in that case.
        if (!IsProfileLabel(subtaskName)) return subtaskName;
        return string.IsNullOrEmpty(gcodeFile) ? null : UnixFileName(gcodeFile);
    }

    /// <summary>
    /// File name suitable for printer FTP (never a slicer profile label like "0.2mm layer…").
    /// </summary>
    private static string? ResolveFtpFileName(string? displayOrResolved, string? gcodeFile)
    {
        if (!string.IsNullOrEmpty(gcodeFile))
        {
            var baseName = UnixFileName(gcodeFile);
            if (!string.IsNullOrWhiteSpace(baseName))
                return baseName;
        }

        if (string.IsNullOrWhiteSpace(displayOrResolved) || IsProfileLabel(displayOrResolved))
            return null;

        return UnixFileName(displayOrResolved);
    }

    /// <summary>
    /// Basename for MQTT/FTP paths. <see cref="Path.GetFileName"/> is wrong on Windows for
    /// Unix paths like <c>/data/Metadata/model.gcode</c>.
    /// </summary>
    private static string UnixFileName(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    /// <summary>
    /// True when the name is a slicer profile label (e.g. "0.2mm layer…" / "0.2mm 层高…"),
    /// not a real print/gcode file name.
    /// </summary>
    public static bool IsProfileLabel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var stem = name.Trim();
        if (stem.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^".gcode.3mf".Length];
        else if (stem.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^".3mf".Length];
        else if (stem.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^".gcode".Length];

        // English slicer profile labels: "0.2mm layer, 2 walls, 15% infill"
        if (stem.Contains("layer", StringComparison.OrdinalIgnoreCase)
            && (stem.Contains("infill", StringComparison.OrdinalIgnoreCase)
                || stem.Contains("wall", StringComparison.OrdinalIgnoreCase)))
            return true;

        // Chinese Bambu Studio profile labels: "0.2mm 层高, 2 层墙, 10% 填充"
        if (stem.Contains('层') && (stem.Contains("填充") || stem.Contains("层高") || stem.Contains("层墙")))
            return true;

        return false;
    }

    /// <summary>
    /// Title passed to cloud task matching. Profile labels must be null or cloud title match fails
    /// and mid-print tray grams stay empty.
    /// </summary>
    private static string? CloudTitleHint(string? fileName, PrintJob? job)
    {
        foreach (var candidate in new[] { fileName, job?.GcodeFileName, job?.PrintFileName })
        {
            if (string.IsNullOrWhiteSpace(candidate) || IsProfileLabel(candidate))
                continue;
            return candidate;
        }
        return null;
    }

    /// <summary>
    /// True when two print titles refer to the same job.
    /// Cloud API uses <c>[Superseded] name</c>; MQTT often sends <c>_Superseded_ name</c>.
    /// </summary>
    public static bool PrintTitlesMatch(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(NormalizePrintTitle(a), NormalizePrintTitle(b), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePrintTitle(string name)
    {
        var s = UnixFileName(name).Trim();
        if (s.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase))
            s = s[..^".gcode.3mf".Length];
        else if (s.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase))
            s = s[..^".3mf".Length];
        else if (s.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase))
            s = s[..^".gcode".Length];

        // [Superseded] / _Superseded_ / Superseded → one token
        s = System.Text.RegularExpressions.Regex.Replace(
            s, @"[\[\]_]*superseded[\[\]_]*", "superseded",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[\s_]+", " ").Trim();
        return s;
    }

    /// <summary>
    /// Finds a recently abandoned Unknown job for this printer that is clearly the same print
    /// (same cloud taskId or same title), so we revive it instead of creating a duplicate.
    /// Finished / Failed / Cancelled jobs are never reused — those ids stay frozen.
    /// </summary>
    private async Task<PrintJob?> TryFindResumableUnknownJobAsync(
        Guid printerId, string? taskId, string? fileName)
    {
        var jobs = await printJobRepository.GetByPrinterIdAsync(printerId);
        var cutoff = DateTime.UtcNow.AddHours(-12);
        return jobs
            .Where(j => j.Status == PrintJobStatus.Unknown)
            .Where(j => j.StartedAt >= cutoff || j.LastUpdatedAt >= cutoff)
            .OrderByDescending(j => j.StartedAt)
            .FirstOrDefault(j =>
                (!string.IsNullOrEmpty(taskId) && j.TaskId == taskId)
                || PrintTitlesMatch(j.PrintFileName, fileName));
    }

    private static Dictionary<string, int> ParseAmsRemain(Guid printerId, JsonElement printEl)
    {
        return AmsMqttTrayParser.TryParse(printerId, printEl, out _, out var remainBySlotKey, out _)
            ? remainBySlotKey
            : new Dictionary<string, int>();
    }

    private sealed record AmsTrayDeduction(int TrayIndex, Guid SpoolId, float Grams, Domain.Models.Spool Spool);

    /// <summary>
    /// HA-style per-tray grams: cloud <c>amsDetailMapping</c> or LAN 3MF <c>slice_info</c> + <c>ams_mapping</c>.
    /// Prefers <see cref="PrintJob.AmsMapping"/> from DB over in-memory cache.
    /// Returns tray index → grams (including trays with no assigned spool yet).
    /// </summary>
    private async Task<IReadOnlyDictionary<int, float>> TryResolveSlicerTrayGramsAsync(
        Guid printerId,
        Printer printer,
        string? fileName,
        string? mqttTaskId,
        bool forActivePrint,
        PrintJob? job = null)
    {
        IReadOnlyDictionary<int, float>? trayGrams = null;
        job ??= (await ResolveJobAsync(mqttTaskId, printerId)).Job;

        // Prefer cloud whenever we have a token (mqtt_cloud, or LAN with cloud linked) — same as HA.
        if (!string.IsNullOrEmpty(printer.SerialNumber) && !string.IsNullOrEmpty(printer.CloudToken))
        {
            var taskId = mqttTaskId ?? job?.TaskId;
            // Never match cloud tasks by slicer profile labels ("0.2mm 层高…") — use taskId / device active.
            var titleHint = CloudTitleHint(fileName, job);

            var usage = forActivePrint
                ? await cloudTaskService.GetActiveTaskUsageAsync(
                    printer.SerialNumber, printer.CloudToken, taskId, titleHint)
                : await cloudTaskService.GetLastTaskUsageAsync(
                    printer.SerialNumber, printer.CloudToken, taskId, titleHint);
            if (usage is not null)
            {
                if (usage.TrayGramsByIndex.Count > 0)
                {
                    trayGrams = usage.TrayGramsByIndex;
                }
                else
                {
                    // Cloud often has plate weight without amsDetailMapping (HA still shows print_weight).
                    logger.LogInformation(
                        "Cloud task has total {Total}g but no amsDetailMapping — attributing to active tray if known",
                        usage.TotalGrams);

                    var traysUsed = new HashSet<int>(statusService.GetAmsTraysUsed(printerId));
                    if (job is not null)
                    {
                        foreach (var t in EnumerateActiveJobTrays(job))
                            traysUsed.Add(t);
                    }

                    if (traysUsed.Count == 1 && GetTraySpoolId(printer, traysUsed.First()) is not null)
                        trayGrams = new Dictionary<int, float> { [traysUsed.First()] = usage.TotalGrams };
                }
            }
        }

        // LAN / local FTP fallback (needs real LAN IP — not the cloud MQTT hostname).
        if ((trayGrams is null || trayGrams.Count == 0) && IsLanPrinterAddress(printer.IpAddress))
        {
            var mapping = ResolveAmsMapping(printerId, job);
            if (mapping.Count == 0)
            {
                logger.LogInformation("No ams_mapping stored for printer {Id} / job {JobId} — cannot map slice_info to trays",
                    printerId, job?.Id);
            }
            else
            {
                var ftpName = fileName ?? job?.GcodeFileName ?? ResolveFtpFileName(job?.PrintFileName, null);
                if (!string.IsNullOrEmpty(ftpName)
                    && !IsProfileLabel(ftpName)
                    && !string.IsNullOrEmpty(printer.AccessCode))
                {
                    var fileBytes = await ftpService.DownloadPrintFileAsync(printer.IpAddress, printer.AccessCode, ftpName);
                    if (fileBytes is not null)
                    {
                        var sliceUsage = gcodeParser.ParseSliceInfoFilamentUsage(fileBytes, mapping);
                        if (sliceUsage is { TrayGramsByIndex.Count: > 0 })
                            trayGrams = sliceUsage.TrayGramsByIndex;
                        else
                            logger.LogInformation("slice_info produced no per-tray grams for '{File}'", ftpName);
                    }
                }
            }
        }

        return trayGrams ?? new Dictionary<int, float>();
    }

    private async Task<IReadOnlyList<AmsTrayDeduction>> TryResolveSlicerTrayDeductionsAsync(
        Guid printerId,
        Printer printer,
        string? fileName,
        string? mqttTaskId,
        bool forActivePrint,
        PrintJob? job = null)
    {
        var trayGrams = await TryResolveSlicerTrayGramsAsync(
            printerId, printer, fileName, mqttTaskId, forActivePrint, job);
        if (trayGrams.Count == 0)
            return [];

        var map = CaptureTraySpoolMap(printer, job ?? new PrintJob { Filaments = [] });
        return await BuildTrayDeductionsAsync(trayGrams, map);
    }

    private static bool IsLanPrinterAddress(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        if (ip.Contains("bambulab.com", StringComparison.OrdinalIgnoreCase)) return false;
        // Accept IPv4 LAN addresses only (cloud MQTT hostnames are not FTP-reachable).
        return System.Net.IPAddress.TryParse(ip, out var addr)
               && addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
    }

    /// <summary>
    /// Stores slicer/cloud planned usage on the running job (no deduction yet) so print history
    /// can show "will use Xg" like HA print_weight.
    /// </summary>
    private async Task TryPopulateEstimatedUsageAsync(
        PrintJob job,
        Guid printerId,
        string? fileName,
        string? mqttTaskId)
    {
        var printer = await printerRepository.GetByIdAsync(printerId);
        if (printer is null) return;

        if (printer.HasAms)
        {
            var trayGrams = await TryResolveSlicerTrayGramsAsync(
                printerId, printer, fileName, mqttTaskId, forActivePrint: true, job);
            if (trayGrams.Count > 0)
            {
                // Only rewrite when cloud/slice improves coverage (more trays or fills a gap).
                var existingWeighted = EnumerateActiveJobTrays(job)
                    .Count(t => GetJobTrayWeight(job, t) is > 0);
                var fillsGap = trayGrams.Any(kv =>
                    kv.Value > 0 && GetJobTrayWeight(job, kv.Key) is null or <= 0);
                if (job.EstimatedGrams is null || trayGrams.Count > existingWeighted || fillsGap)
                {
                    var map = CaptureTraySpoolMap(printer, job);
                    await ApplyEstimatedTrayGramsAsync(job, printer, trayGrams, map);
                    return;
                }
            }
        }

        // Total-only estimate (no per-tray breakdown yet).
        float? total = null;
        Dictionary<int, float>? trayGramsFallback = null;

        if (!string.IsNullOrEmpty(printer.SerialNumber)
            && !string.IsNullOrEmpty(printer.CloudToken))
        {
            var usage = await cloudTaskService.GetActiveTaskUsageAsync(
                printer.SerialNumber, printer.CloudToken, mqttTaskId ?? job.TaskId,
                CloudTitleHint(fileName, job));
            total = usage?.TotalGrams;
            if (usage is { TrayGramsByIndex.Count: > 0 })
                trayGramsFallback = usage.TrayGramsByIndex.ToDictionary(kv => kv.Key, kv => kv.Value);
        }

        if ((total is null || total <= 0)
            && !string.IsNullOrEmpty(fileName)
            && !IsProfileLabel(fileName)
            && IsLanPrinterAddress(printer.IpAddress)
            && !string.IsNullOrEmpty(printer.AccessCode))
        {
            var mapping = ResolveAmsMapping(printerId, job);
            var fileBytes = await ftpService.DownloadPrintFileAsync(printer.IpAddress, printer.AccessCode, fileName);
            if (fileBytes is not null)
            {
                var slice = gcodeParser.ParseSliceInfoFilamentUsage(fileBytes, mapping);
                total ??= slice?.PlateWeightG;
                if (slice is { TrayGramsByIndex.Count: > 0 })
                    trayGramsFallback ??= slice.TrayGramsByIndex.ToDictionary(kv => kv.Key, kv => kv.Value);

                if (total is null)
                {
                    var mm = gcodeParser.ParseFilamentUsedMm(fileBytes, fileName);
                    if (mm is not null && job.SpoolId is Guid spoolId)
                    {
                        var spool = await spoolRepository.GetByIdAsync(spoolId);
                        if (spool is not null) total = MmToGrams(mm.Value, spool);
                    }
                }
            }
        }

        // Attribute total plate weight to active tray(s) when mapping was missing.
        if ((trayGramsFallback is null || trayGramsFallback.Count == 0) && total is > 0 && printer.HasAms)
        {
            var traysUsed = statusService.GetAmsTraysUsed(printerId);
            if (traysUsed.Count == 1)
                trayGramsFallback = new Dictionary<int, float> { [traysUsed.First()] = total.Value };
        }

        if (trayGramsFallback is { Count: > 0 })
        {
            var map = CaptureTraySpoolMap(printer, job);
            await ApplyEstimatedTrayGramsAsync(job, printer, trayGramsFallback, map);
            return;
        }

        if (total is null or <= 0) return;

        job.EstimatedGrams = total.Value;

        // Prefer a single planned filament row with tray badge when we can resolve the tray.
        if (printer.HasAms)
        {
            int? trayIndex = null;
            Guid? spoolId = job.SpoolId;

            if (spoolId is Guid sid)
                trayIndex = FindTrayIndexForSpool(printer, sid);

            if (trayIndex is null)
            {
                var traysUsed = statusService.GetAmsTraysUsed(printerId);
                if (traysUsed.Count == 1)
                {
                    trayIndex = traysUsed.First();
                    spoolId ??= GetTraySpoolId(printer, trayIndex.Value);
                }
            }

            // Fall back to any already-active job tray column.
            trayIndex ??= EnumerateActiveJobTrays(job).Cast<int?>().FirstOrDefault();

            if (trayIndex is int ti)
            {
                MarkJobTrayActive(job, ti);
                SetJobTrayWeight(job, ti, total.Value);
                spoolId ??= GetTraySpoolId(printer, ti);

                if (spoolId is Guid resolvedSpoolId)
                {
                    var spool = await spoolRepository.GetByIdAsync(resolvedSpoolId);
                    if (spool is not null)
                    {
                        job.SpoolId = resolvedSpoolId;
                        job.Filaments.Clear();
                        job.Filaments.Add(new PrintJobFilament
                        {
                            Id = Guid.NewGuid(),
                            PrintJobId = job.Id,
                            SpoolId = spool.Id,
                            ColorName = spool.ColorName,
                            ColorHex = spool.ColorHex,
                            Material = spool.Material,
                            GramsUsed = total.Value,
                            SlotIndex = ti,
                        });
                    }
                }
            }
        }

        job.LastUpdatedAt = DateTime.UtcNow;
        await printJobRepository.UpdateAsync(job);
        logger.LogInformation("Stored estimated {Grams:F1}g on job {JobId}", total.Value, job.Id);
    }

    /// <summary>
    /// Marks PrintJob tray Active flags from MQTT (<c>tray_now</c> / mapping / trays-used).
    /// Spool UIDs stay on the Printer table — look them up when a flag is true.
    /// Writes TrayNWeight when MQTT reports <c>tray_weight_used</c>, or keeps estimated grams.
    /// Also keeps PrintJobFilament rows for history colors.
    /// </summary>
    private async Task SyncActiveTraysOntoJobAsync(
        PrintJob job,
        Guid printerId,
        int? activeTrayIndex = null,
        JsonElement? printEl = null)
    {
        var printer = await printerRepository.GetByIdAsync(printerId);
        if (printer is null) return;

        if (!printer.HasAms)
        {
            if (!job.ExtraActive)
            {
                job.ExtraActive = true;
                job.SpoolId ??= printer.ExtraSpoolId;
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }
            return;
        }

        // Source of truth: tray_now / ams_mapping / trays-used / cloud filament plan —
        // NOT "every AMS slot that currently has a spool loaded" (that falsely marked T3).
        var trays = new SortedSet<int>();
        var wantExtra = false;
        var mapping = ResolveAmsMapping(printerId, job);
        var hasPlan = mapping.Count > 0
                      || (job.EstimatedGrams is > 0 && (
                          job.Filaments.Any(f => f.GramsUsed > 0)
                          || job.Tray1Weight is > 0 || job.Tray2Weight is > 0
                          || job.Tray3Weight is > 0 || job.Tray4Weight is > 0
                          || job.ExtraWeight is > 0));

        if (activeTrayIndex is int at && at is >= 0 and <= 3)
            trays.Add(at);
        else if (activeTrayIndex == 254)
            wantExtra = true;

        foreach (var mapped in mapping)
        {
            if (mapped is >= 0 and <= 3) trays.Add(mapped);
            if (mapped == 254) wantExtra = true;
        }

        foreach (var used in statusService.GetAmsTraysUsed(printerId))
        {
            if (used is >= 0 and <= 3) trays.Add(used);
            if (used == 254) wantExtra = true;
        }

        foreach (var f in job.Filaments.Where(f => f.GramsUsed > 0))
        {
            if (f.SlotIndex is >= 0 and <= 3) trays.Add(f.SlotIndex);
            if (f.SlotIndex == 254) wantExtra = true;
        }

        if (job.Tray1Weight is > 0) trays.Add(0);
        if (job.Tray2Weight is > 0) trays.Add(1);
        if (job.Tray3Weight is > 0) trays.Add(2);
        if (job.Tray4Weight is > 0) trays.Add(3);
        if (job.ExtraWeight is > 0) wantExtra = true;

        if (printEl is JsonElement peExtra && IsExternalTrayNow(peExtra))
            wantExtra = true;

        // Keep trays already marked on this job. MQTT often sends tray_now=255 between
        // color swaps; without this we cleared T1/T3/T4 Active and Print History went blank
        // even though EstimatedGrams / weights were still on the row.
        foreach (var existing in EnumerateActiveJobTrays(job))
        {
            if (existing is >= 0 and <= 3) trays.Add(existing);
            if (existing == 254) wantExtra = true;
        }

        if (trays.Count == 0 && !hasPlan && !wantExtra)
        {
            var occupied = new List<int>();
            if (printer.Tray1Occupied && printer.Tray1SpoolId is not null) occupied.Add(0);
            if (printer.Tray2Occupied && printer.Tray2SpoolId is not null) occupied.Add(1);
            if (printer.Tray3Occupied && printer.Tray3SpoolId is not null) occupied.Add(2);
            if (printer.Tray4Occupied && printer.Tray4SpoolId is not null) occupied.Add(3);
            if (occupied.Count == 1)
                trays.Add(occupied[0]);
        }

        if (trays.Count == 0 && !wantExtra && !hasPlan
            && !job.Tray1Active && !job.Tray2Active && !job.Tray3Active && !job.Tray4Active
            && !job.ExtraActive)
            return;

        var mqttWeights = printEl is JsonElement pe
            ? ParseMqttTrayWeightsUsed(pe)
            : new Dictionary<int, float>();

        var dirty = false;

        // Grow Active flags to match the known tray set. Never clear a tray that is already
        // active solely because tray_now briefly disappeared (see union above).
        for (var i = 0; i < 4; i++)
        {
            if (!trays.Contains(i) || IsJobTrayActive(job, i)) continue;
            SetJobTrayActive(job, i, true);
            dirty = true;
        }

        if (wantExtra != job.ExtraActive)
        {
            job.ExtraActive = wantExtra;
            dirty = true;
        }

        foreach (var trayIndex in trays)
        {
            if (mqttWeights.TryGetValue(trayIndex, out var mqttG) && mqttG > 0
                && GetJobTrayWeight(job, trayIndex) is null)
            {
                SetJobTrayWeight(job, trayIndex, mqttG);
                dirty = true;
            }
        }

        // Primary spool = printer assignment for the MQTT-active tray (or Extra).
        Guid? preferredSpoolId = null;
        int primaryTray = -1;
        if (wantExtra && (activeTrayIndex == 254 || trays.Count == 0))
        {
            primaryTray = 254;
            preferredSpoolId = printer.ExtraSpoolId;
        }
        else if (trays.Count > 0)
        {
            primaryTray = activeTrayIndex is int a && trays.Contains(a) ? a : trays.Min();
            preferredSpoolId = GetTraySpoolId(printer, primaryTray);
        }

        if (preferredSpoolId is Guid primarySpool && job.SpoolId != primarySpool)
        {
            job.SpoolId = primarySpool;
            dirty = true;
        }
        else if (wantExtra)
        {
            job.SpoolId ??= printer.ExtraSpoolId;
        }

        // Once estimated grams are on filament rows, don't rewrite them — only tray flags/weights.
        if (job.EstimatedGrams is > 0 && job.Filaments.Any(f => f.GramsUsed > 0))
        {
            if (dirty)
            {
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }
            return;
        }

        if (preferredSpoolId is null && !wantExtra)
        {
            if (dirty)
            {
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }
            return;
        }

        if (trays.Count == 0 && !wantExtra)
        {
            if (dirty)
            {
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }
            return;
        }

        var plannedSlots = new SortedSet<int>(trays);
        if (wantExtra) plannedSlots.Add(254);

        // Rewrite filament rows only when the tray set changes — not when we only flip Active flags.
        var traysChanged =
            job.Filaments.Count == 0
            || !plannedSlots.SetEquals(job.Filaments.Where(f => f.SlotIndex >= 0 || f.SlotIndex == 254)
                .Select(f => f.SlotIndex));

        if (!traysChanged)
        {
            if (dirty)
            {
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }
            return;
        }

        var priorGrams = job.Filaments
            .Where(f => f.SlotIndex >= 0 || f.SlotIndex == 254)
            .ToDictionary(f => f.SlotIndex, f => f.GramsUsed);

        job.Filaments.Clear();
        PrintJobFilament? primary = null;
        foreach (var trayIndex in plannedSlots)
        {
            var spoolId = GetTraySpoolId(printer, trayIndex);
            if (spoolId is null) continue;
            var spool = await spoolRepository.GetByIdAsync(spoolId.Value);
            if (spool is null) continue;

            var grams = GetJobTrayWeight(job, trayIndex)
                        ?? (priorGrams.TryGetValue(trayIndex, out var pg) ? pg : 0f);

            var row = new PrintJobFilament
            {
                Id = Guid.NewGuid(),
                PrintJobId = job.Id,
                SpoolId = spool.Id,
                ColorName = spool.ColorName,
                ColorHex = spool.ColorHex,
                Material = spool.Material,
                GramsUsed = grams,
                SlotIndex = trayIndex,
            };
            job.Filaments.Add(row);
            if (trayIndex == primaryTray) primary = row;
            primary ??= row;
        }

        if (primary is null && !dirty) return;

        job.LastUpdatedAt = DateTime.UtcNow;
        await printJobRepository.UpdateAsync(job);
        logger.LogInformation(
            "Synced AMS trays onto job {JobId}: primary {Tray} spool {SpoolId}; active=[{Active}]",
            job.Id,
            primaryTray == 254 ? "Extra" : $"T{primaryTray + 1}",
            preferredSpoolId,
            string.Join(", ", EnumerateActiveJobTrays(job).Select(t =>
                t == 254
                    ? $"Extra:{(GetJobTrayWeight(job, t) is float ew ? $"{ew:F1}g" : "—")}"
                    : $"T{t + 1}:{(GetJobTrayWeight(job, t) is float w ? $"{w:F1}g" : "—")}")));
    }

    /// <summary>Marks a job tray Active=true. Spool stays on the Printer table.</summary>
    private static bool MarkJobTrayActive(PrintJob job, int trayIndex)
    {
        if (IsJobTrayActive(job, trayIndex)) return false;
        SetJobTrayActive(job, trayIndex, true);
        return true;
    }

    private static bool IsJobTrayActive(PrintJob job, int trayIndex) => trayIndex switch
    {
        0 => job.Tray1Active,
        1 => job.Tray2Active,
        2 => job.Tray3Active,
        3 => job.Tray4Active,
        254 => job.ExtraActive,
        _ => false
    };

    private static void SetJobTrayActive(PrintJob job, int trayIndex, bool active)
    {
        switch (trayIndex)
        {
            case 0: job.Tray1Active = active; break;
            case 1: job.Tray2Active = active; break;
            case 2: job.Tray3Active = active; break;
            case 3: job.Tray4Active = active; break;
            case 254: job.ExtraActive = active; break;
        }
    }

    private static float? GetJobTrayWeight(PrintJob job, int trayIndex) => trayIndex switch
    {
        0 => job.Tray1Weight,
        1 => job.Tray2Weight,
        2 => job.Tray3Weight,
        3 => job.Tray4Weight,
        254 => job.ExtraWeight,
        _ => null
    };

    private static void SetJobTrayWeight(PrintJob job, int trayIndex, float? grams)
    {
        switch (trayIndex)
        {
            case 0: job.Tray1Weight = grams; break;
            case 1: job.Tray2Weight = grams; break;
            case 2: job.Tray3Weight = grams; break;
            case 3: job.Tray4Weight = grams; break;
            case 254: job.ExtraWeight = grams; break;
        }
    }

    private static IEnumerable<int> EnumerateActiveJobTrays(PrintJob job)
    {
        if (job.Tray1Active) yield return 0;
        if (job.Tray2Active) yield return 1;
        if (job.Tray3Active) yield return 2;
        if (job.Tray4Active) yield return 3;
        if (job.ExtraActive) yield return 254;
    }

    /// <summary>
    /// Reads per-tray grams from MQTT AMS tray objects.
    /// Prefers <c>tray_weight_used</c>; falls back to <c>tray_weight</c> when used is absent.
    /// </summary>
    private static Dictionary<int, float> ParseMqttTrayWeightsUsed(JsonElement printEl)
    {
        var result = new Dictionary<int, float>();
        if (!printEl.TryGetProperty("ams", out var amsRoot)) return result;
        if (!amsRoot.TryGetProperty("ams", out var units) || units.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var unit in units.EnumerateArray())
        {
            if (!unit.TryGetProperty("tray", out var trays) || trays.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var tray in trays.EnumerateArray())
            {
                var idRaw = tray.TryGetProperty("id", out var idEl)
                    ? (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var n)
                        ? n.ToString(CultureInfo.InvariantCulture)
                        : idEl.GetString())
                    : null;
                if (!int.TryParse(idRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var trayId)
                    || trayId is < 0 or > 3)
                    continue;

                // Prefer tray_weight_used (filament used). Do not use tray_weight (remaining on spool).
                if (TryReadMqttFloat(tray, "tray_weight_used", out var used) && used > 0)
                    result[trayId] = used;
            }
        }

        return result;
    }

    private static bool TryReadMqttFloat(JsonElement obj, string prop, out float value)
    {
        value = 0;
        if (!obj.TryGetProperty(prop, out var el)) return false;
        var raw = el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetSingle(out var f) => f.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String => el.GetString(),
            _ => el.ToString()
        };
        return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private async Task ApplyEstimatedTrayUsageAsync(PrintJob job, IReadOnlyList<AmsTrayDeduction> deductions)
    {
        var printer = await printerRepository.GetByIdAsync(job.PrinterId);
        if (printer is null) return;
        var trayGrams = deductions.ToDictionary(d => d.TrayIndex, d => d.Grams);
        var map = CaptureTraySpoolMap(printer, job);
        foreach (var d in deductions)
            map[d.TrayIndex] = d.SpoolId;
        await ApplyEstimatedTrayGramsAsync(job, printer, trayGrams, map);
    }

    /// <summary>
    /// Writes cloud/slice per-tray grams onto the job (Active + Weight + filament rows).
    /// Tray weights are stored even when the printer has no spool assigned yet — HA does the same.
    /// </summary>
    private async Task ApplyEstimatedTrayGramsAsync(
        PrintJob job,
        Printer printer,
        IReadOnlyDictionary<int, float> trayGrams,
        IReadOnlyDictionary<int, Guid>? traySpoolMap = null)
    {
        var planned = trayGrams
            .Where(kv => kv.Value > 0)
            .Select(kv => kv.Key)
            .ToHashSet();
        if (planned.Count == 0) return;

        job.EstimatedGrams = trayGrams.Where(kv => kv.Value > 0).Sum(kv => kv.Value);

        for (var i = 0; i < 4; i++)
        {
            SetJobTrayActive(job, i, planned.Contains(i));
            SetJobTrayWeight(job, i, planned.Contains(i) ? trayGrams[i] : null);
        }
        SetJobTrayActive(job, 254, planned.Contains(254));
        SetJobTrayWeight(job, 254, planned.Contains(254) ? trayGrams[254] : null);

        // Cloud/slice trays are the print plan (same source HA uses for print_weight attrs).
        job.AmsMapping = SerializeAmsMapping(planned.OrderBy(i => i).ToList());

        job.Filaments.Clear();
        Domain.Models.Spool? primarySpool = null;
        float primaryGrams = -1;
        foreach (var trayIndex in planned.OrderBy(i => i))
        {
            var grams = trayGrams[trayIndex];
            Guid? spoolId = null;
            if (traySpoolMap is not null && traySpoolMap.TryGetValue(trayIndex, out var mapped))
                spoolId = mapped;
            spoolId ??= GetTraySpoolId(printer, trayIndex);

            Domain.Models.Spool? spool = null;
            if (spoolId is Guid sid)
                spool = await spoolRepository.GetByIdAsync(sid);

            var (mqttColorName, mqttColorHex, mqttMaterial) = GetTrayMqttHint(printer, trayIndex);
            job.Filaments.Add(new PrintJobFilament
            {
                Id = Guid.NewGuid(),
                PrintJobId = job.Id,
                SpoolId = spool?.Id,
                ColorName = spool?.ColorName ?? mqttColorName,
                ColorHex = spool?.ColorHex ?? mqttColorHex,
                Material = spool?.Material ?? mqttMaterial,
                GramsUsed = grams,
                SlotIndex = trayIndex,
            });

            if (spool is not null && grams > primaryGrams)
            {
                primaryGrams = grams;
                primarySpool = spool;
            }

            logger.LogInformation(
                "Slicer/cloud usage tray {Tray} → {Grams:F2}g (spool {SpoolId})",
                trayIndex == 254 ? "Extra" : $"T{trayIndex + 1}",
                grams,
                spool?.Id);
        }

        if (primarySpool is not null)
            job.SpoolId = primarySpool.Id;

        job.LastUpdatedAt = DateTime.UtcNow;
        await printJobRepository.UpdateAsync(job);
        logger.LogInformation(
            "Applied estimated tray usage on job {JobId}: {Total:F2}g across {Count} tray(s)",
            job.Id, job.EstimatedGrams, planned.Count);
    }

    private async Task<IReadOnlyList<AmsTrayDeduction>> BuildTrayDeductionsAsync(
        IReadOnlyDictionary<int, float> trayGrams,
        IReadOnlyDictionary<int, Guid> traySpoolMap)
    {
        var deductions = new List<AmsTrayDeduction>();
        foreach (var (trayIndex, grams) in trayGrams.OrderBy(kv => kv.Key))
        {
            if (grams <= 0) continue;
            if (!traySpoolMap.TryGetValue(trayIndex, out var spoolId)) continue;

            var spool = await spoolRepository.GetByIdAsync(spoolId);
            if (spool is null) continue;

            logger.LogInformation(
                "Slicer/cloud usage tray {TrayIndex} → {Grams:F1}g (spool {SpoolId})",
                trayIndex, grams, spool.Id);

            deductions.Add(new AmsTrayDeduction(trayIndex, spool.Id, grams, spool));
        }

        return deductions;
    }

    /// <summary>
    /// Live <see cref="Printer"/> tray columns (<c>Tray1SpoolId</c>… / Extra) are the source of
    /// truth for finish deductions. Filament rows only fill gaps if a tray link was cleared.
    /// </summary>
    private static Dictionary<int, Guid> CaptureTraySpoolMap(Printer printer, PrintJob job)
    {
        var map = new Dictionary<int, Guid>();
        foreach (var trayIndex in new[] { 0, 1, 2, 3, 254 })
        {
            var id = GetTraySpoolId(printer, trayIndex);
            if (id is Guid spoolId)
                map[trayIndex] = spoolId;
        }

        foreach (var f in job.Filaments)
        {
            if (f.SpoolId is not Guid sid) continue;
            if (f.SlotIndex is < 0 and not 254) continue;
            map.TryAdd(f.SlotIndex, sid);
        }

        return map;
    }

    /// <summary>
    /// Per-tray grams already persisted on the PrintJob (Tray*Weight, else filament rows).
    /// Used on FINISH when cloud/FTP did not return a fresh amsDetailMapping.
    /// </summary>
    private static IReadOnlyDictionary<int, float> CollectJobTrayGrams(PrintJob job)
    {
        var trayGrams = new Dictionary<int, float>();
        foreach (var trayIndex in new[] { 0, 1, 2, 3, 254 })
        {
            var w = GetJobTrayWeight(job, trayIndex);
            if (w is > 0)
                trayGrams[trayIndex] = w.Value;
        }

        foreach (var f in job.Filaments)
        {
            if (f.GramsUsed <= 0) continue;
            if (f.SlotIndex is < 0 and not 254) continue;
            if (!trayGrams.ContainsKey(f.SlotIndex))
                trayGrams[f.SlotIndex] = f.GramsUsed;
        }

        return trayGrams;
    }

    /// <summary>
    /// For each AMS tray that dropped remain % (prefer trays seen in <c>tray_now</c>),
    /// compute grams and map to that tray's assigned spool.
    /// Example: tray 1 used ~12g and tray 3 used ~150g → two deductions on those spools.
    /// </summary>
    private async Task<IReadOnlyList<AmsTrayDeduction>> TryResolveAmsTrayDeductionsAsync(
        Guid printerId,
        Printer printer,
        Dictionary<string, int> currentRemain)
    {
        var snapshot = statusService.GetAmsSnapshot(printerId);
        if (snapshot is null || currentRemain.Count == 0 || snapshot.SlotRemainPct.Count == 0)
        {
            logger.LogWarning("AMS remain snapshot or current data missing — cannot calculate grams from AMS");
            return [];
        }

        // Prefer trays that were active during the print; also include any tray with a remain drop
        // in case tray_now was missed for a slot that clearly used filament.
        var traysUsed = statusService.GetAmsTraysUsed(printerId) ?? Array.Empty<int>();
        var traysWithDelta = Enumerable.Range(0, 4)
            .Where(i =>
            {
                var key = $"unit_0_tray_{i}";
                return snapshot.SlotRemainPct.TryGetValue(key, out var startPct)
                       && currentRemain.TryGetValue(key, out var endPct)
                       && startPct - endPct > 0;
            });
        var candidateTrays = traysUsed.Count > 0
            ? traysUsed.Union(traysWithDelta).ToArray()
            : traysWithDelta.ToArray();

        var deductions = new List<AmsTrayDeduction>();

        foreach (var trayIndex in candidateTrays.OrderBy(i => i))
        {
            var slotKey = $"unit_0_tray_{trayIndex}";
            if (!snapshot.SlotRemainPct.TryGetValue(slotKey, out var startPct)) continue;
            if (!currentRemain.TryGetValue(slotKey, out var endPct)) continue;

            var delta = startPct - endPct;
            if (delta <= 0) continue;

            var spoolId = GetTraySpoolId(printer, trayIndex);
            if (spoolId is null) continue;

            var spool = await spoolRepository.GetByIdAsync(spoolId.Value);
            if (spool is null) continue;

            var grams = delta / 100f * spool.CurrentWeightG;
            if (grams <= 0) continue;

            logger.LogInformation(
                "AMS remain delta {Delta}% on tray {TrayIndex} → {Grams:F1}g (spool {SpoolId})",
                delta, trayIndex, grams, spool.Id);

            deductions.Add(new AmsTrayDeduction(trayIndex, spool.Id, grams, spool));
        }

        if (deductions.Count == 0)
            logger.LogInformation("AMS remain unchanged on tracked trays — no filament deducted");

        return deductions;
    }

    private static string SerializeAmsMapping(IReadOnlyList<int> mapping) =>
        string.Join(',', mapping);

    private static IReadOnlyList<int> ParseStoredAmsMapping(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<int>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                continue;
            if (n is >= 0 and <= 3 || n == 254)
                list.Add(n);
        }
        return list;
    }

    /// <summary>DB <see cref="PrintJob.AmsMapping"/> first, then in-memory MQTT cache.</summary>
    private IReadOnlyList<int> ResolveAmsMapping(Guid printerId, PrintJob? job)
    {
        var fromJob = ParseStoredAmsMapping(job?.AmsMapping);
        if (fromJob.Count > 0) return fromJob;
        return statusService.GetAmsMapping(printerId);
    }

    private static Guid? GetTraySpoolId(Printer printer, int trayIndex) => trayIndex switch
    {
        0 => printer.Tray1SpoolId,
        1 => printer.Tray2SpoolId,
        2 => printer.Tray3SpoolId,
        3 => printer.Tray4SpoolId,
        254 => printer.ExtraSpoolId,
        _ => null
    };

    private static (string? ColorName, string? ColorHex, string? Material) GetTrayMqttHint(
        Printer printer, int trayIndex) => trayIndex switch
    {
        0 => (printer.Tray1MqttColorName, printer.Tray1MqttColorHex, printer.Tray1MqttMaterial),
        1 => (printer.Tray2MqttColorName, printer.Tray2MqttColorHex, printer.Tray2MqttMaterial),
        2 => (printer.Tray3MqttColorName, printer.Tray3MqttColorHex, printer.Tray3MqttMaterial),
        3 => (printer.Tray4MqttColorName, printer.Tray4MqttColorHex, printer.Tray4MqttMaterial),
        254 => (printer.ExtraMqttColorName, printer.ExtraMqttColorHex, printer.ExtraMqttMaterial),
        _ => (null, null, null)
    };

    private static int? FindTrayIndexForSpool(Printer printer, Guid spoolId)
    {
        if (printer.Tray1SpoolId == spoolId) return 0;
        if (printer.Tray2SpoolId == spoolId) return 1;
        if (printer.Tray3SpoolId == spoolId) return 2;
        if (printer.Tray4SpoolId == spoolId) return 3;
        if (printer.ExtraSpoolId == spoolId) return 254;
        return null;
    }

    /// <summary>
    /// Parses <c>ams.tray_now</c>. Values 0–3 are AMS unit 0 slots; 254 is Extra; 255 is none.
    /// Multi-AMS indexes use <c>(ams_id * 4) + tray_id</c> — only unit 0 (0–3) is mapped today.
    /// </summary>
    private static bool TryParseTrayNowIndex(JsonElement printEl, out int trayIndex)
    {
        trayIndex = -1;
        if (!printEl.TryGetProperty("ams", out var amsRoot)) return false;
        if (!amsRoot.TryGetProperty("tray_now", out var trayNowEl)) return false;

        var raw = trayNowEl.ValueKind switch
        {
            JsonValueKind.Number when trayNowEl.TryGetInt32(out var n) => n.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String => trayNowEl.GetString(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return false;
        if (value == 254)
        {
            trayIndex = 254;
            return true;
        }
        if (value is 255) return false;
        if (value is < 0 or > 3) return false;

        trayIndex = value;
        return true;
    }

    /// <summary>True when MQTT <c>tray_now</c> is the external / Extra spool (254).</summary>
    private static bool IsExternalTrayNow(JsonElement printEl) =>
        TryParseTrayNowIndex(printEl, out var idx) && idx == 254;

    /// <summary>
    /// Parses MQTT <c>print.ams_mapping</c>: slicer filament index → AMS tray index (0-based).
    /// </summary>
    private static bool TryParseAmsMapping(JsonElement printEl, out int[] mapping)
    {
        mapping = [];
        if (!printEl.TryGetProperty("ams_mapping", out var mapEl) || mapEl.ValueKind != JsonValueKind.Array)
            return false;

        var list = new List<int>();
        foreach (var item in mapEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n))
                list.Add(n);
            else if (item.ValueKind == JsonValueKind.String
                     && int.TryParse(item.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
                list.Add(s);
            else
                return false;
        }

        if (list.Count == 0) return false;
        mapping = list.ToArray();
        return true;
    }

    private async Task TryUpdatePrinterNameAsync(Guid printerId, string devName)
    {
        try
        {
            var printer = await printerRepository.GetByIdAsync(printerId);
            if (printer == null) return;
            // Only overwrite if the current name looks like an auto-generated fallback
            if (printer.Name == devName) return;
            if (!printer.Name.StartsWith("Bambu ") && !printer.Name.Contains('.')) return;
            printer.Name = devName;
            await printerRepository.UpdateAsync(printer);
            logger.LogInformation("Updated printer {Id} name from MQTT info → {Name}", printerId, devName);
        }
        catch (Exception ex)
        {
            logger.LogDebug("Failed to update printer name: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Creates a running PrintJob and immediately stamps AMS tray Active flags from the
    /// first MQTT that opened the print (<c>tray_now</c> / <c>ams_mapping</c>).
    /// </summary>
    private async Task<PrintJob?> OpenPrintJobAsync(
        Guid printerId,
        string? fileName,
        string? taskId,
        int remainingMinutes,
        int? activeTrayIndex = null,
        string? gcodeFileName = null,
        IReadOnlyList<int>? amsMapping = null,
        JsonElement? printEl = null)
    {
        var printer = await printerRepository.GetByIdAsync(printerId);
        Guid? spoolId = null;
        if (printer is not null)
        {
            if (printer.HasAms)
            {
                // Only link a spool when MQTT already reported which tray is active.
                // Do not fall back to Tray1 — that caused wrong-spool history.
                if (activeTrayIndex is int ti)
                    spoolId = GetTraySpoolId(printer, ti);
            }
            else
            {
                spoolId = printer.ExtraSpoolId;
            }
        }

        var spool = spoolId.HasValue ? await spoolRepository.GetByIdAsync(spoolId.Value) : null;

        var now = DateTime.UtcNow;
        var jobId = Guid.NewGuid();
        var job = await printJobRepository.CreateAsync(new PrintJob
        {
            Id = jobId,
            PrinterId = printerId,
            SpoolId = spool?.Id,
            PrintFileName = fileName,
            GcodeFileName = gcodeFileName,
            AmsMapping = amsMapping is { Count: > 0 } ? SerializeAmsMapping(amsMapping) : null,
            TaskId = taskId,
            Status = PrintJobStatus.Running,
            Source = "mqtt",
            StartedAt = now,
            LastUpdatedAt = now,
            EstimatedFinishTime = remainingMinutes > 0 ? remainingMinutes : null,
        });

        if (job == null) return null;

        // First AMS values from this MQTT → PrintJob tray columns (before cloud grams arrive).
        if (printer is not null)
        {
            await SyncActiveTraysOntoJobAsync(job, printerId, activeTrayIndex, printEl);

            if (!printer.HasAms && printer.ExtraSpoolId is not null && !job.ExtraActive)
            {
                job.ExtraActive = true;
                job.LastUpdatedAt = DateTime.UtcNow;
                await printJobRepository.UpdateAsync(job);
            }
        }

        // If MQTT gave no task ID, ask the Bambu Cloud API immediately
        if (job.TaskId == null)
        {
            if (printer?.Protocol == "mqtt_cloud"
                && !string.IsNullOrEmpty(printer.SerialNumber)
                && !string.IsNullOrEmpty(printer.CloudToken))
            {
                var cloudId = await cloudTaskService.GetActiveTaskIdAsync(printer.SerialNumber, printer.CloudToken);
                if (cloudId != null)
                {
                    job.TaskId = cloudId;
                    job.LastUpdatedAt = DateTime.UtcNow;
                    await printJobRepository.UpdateAsync(job);
                    logger.LogInformation("Backfilled TaskId {TaskId} from cloud API for job {JobId}", cloudId, job.Id);
                }
            }
        }

        logger.LogInformation(
            "Print started — printer: {PrinterId}, file: {File}, gcode: {Gcode}, taskId: {TaskId}, tray: {Tray}, mapping: {Mapping}, active=[{Active}]",
            printerId, fileName ?? "pending", gcodeFileName ?? "none", job.TaskId ?? "none",
            activeTrayIndex is int at ? $"T{at + 1}" : "unknown",
            job.AmsMapping ?? "none",
            string.Join(", ", EnumerateActiveJobTrays(job).Select(t => $"T{t + 1}")));
        await LogPrintTransitionAsync(printerId, "PrintStarted", "Started", "ti-printer", fileName,
            await BuildPrintSnapshotAsync(printer, spool, remainingMinutes, jobId));
        return job;
    }

    private async Task LogPrintTransitionAsync(Guid printerId, string eventType, string action, string icon, string? fileName, string? snapshot = null)
    {
        var printer = await printerRepository.GetByIdAsync(printerId);
        var printerName = printer?.Name ?? "Unknown printer";
        string? description = null;
        if (fileName != null)
            description = eventType == "PrintStarted"
                ? $"printing - {fileName}"
                : $"{action.ToLower()} {fileName}";
        await activityService.LogAsync(eventType, action, "Printer", printerName, printerId, description, icon, snapshot);
    }

    private async Task<string?> BuildPrintSnapshotAsync(
        Domain.Models.Printer? printer,
        Domain.Models.Spool? activeSpool,
        int estimatedMins = 0,
        Guid? printJobId = null,
        float? estimatedGrams = null)
    {
        if (printer is null && activeSpool is null && estimatedMins <= 0 && printJobId is null && estimatedGrams is null)
            return null;

        var loaded = printer is not null
            ? await BuildLoadedSpoolsAsync(printer, activeSpool)
            : new List<object>();

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            brand         = activeSpool?.Brand,
            material      = activeSpool?.Material,
            colorHex      = activeSpool?.ColorHex,
            colorName     = activeSpool?.ColorName,
            weight        = activeSpool is null ? (int?)null : (int)Math.Round(activeSpool.CurrentWeightG),
            estimatedMins = estimatedMins > 0 ? estimatedMins : (int?)null,
            estimatedGrams = estimatedGrams is > 0 ? estimatedGrams : null,
            printJobId    = printJobId?.ToString(),
            hasAms        = printer?.HasAms ?? false,
            loadedSpools  = loaded.Count > 0 ? loaded : null,
        });
    }

    private async Task<List<object>> BuildLoadedSpoolsAsync(Domain.Models.Printer printer, Domain.Models.Spool? activeSpool)
    {
        var loaded = new List<object>();

        if (printer.HasAms)
        {
            var trays = new (int slot, Guid? id)[]
            {
                (0, printer.Tray1SpoolId), (1, printer.Tray2SpoolId),
                (2, printer.Tray3SpoolId), (3, printer.Tray4SpoolId),
            };
            foreach (var (slot, id) in trays)
            {
                if (!id.HasValue) continue;
                var s = await spoolRepository.GetByIdAsync(id.Value);
                if (s is null) continue;
                loaded.Add(new
                {
                    slot,
                    brand     = s.Brand,
                    colorName = s.ColorName,
                    colorHex  = s.ColorHex,
                    material  = s.Material,
                    weight    = (int)Math.Round(s.CurrentWeightG),
                    isActive  = activeSpool?.Id == s.Id,
                });
            }
            return loaded;
        }

        var spoolId = activeSpool?.Id ?? printer.ExtraSpoolId;
        if (!spoolId.HasValue) return loaded;

        var spool = activeSpool ?? await spoolRepository.GetByIdAsync(spoolId.Value);
        if (spool is null) return loaded;

        loaded.Add(new
        {
            slot      = 0,
            brand     = spool.Brand,
            colorName = spool.ColorName,
            colorHex  = spool.ColorHex,
            material  = spool.Material,
            weight    = (int)Math.Round(spool.CurrentWeightG),
            isActive  = true,
        });
        return loaded;
    }

    private async Task ClosePrintJobAsync(
        PrintJob job,
        Guid printerId,
        string gcodeState,
        float? grams,
        string? fileName,
        string? taskId = null,
        IReadOnlyList<AmsTrayDeduction>? trayDeductions = null)
    {
        var now = DateTime.UtcNow;

        job.Status = gcodeState switch
        {
            "FINISH"  => PrintJobStatus.Finished,
            "FAILED"  => PrintJobStatus.Failed,
            _         => PrintJobStatus.Cancelled
        };
        job.FinishedAt = now;
        job.LastUpdatedAt = now;
        bool fileNameJustLearned = job.PrintFileName == null && fileName != null;
        job.PrintFileName ??= fileName;
        if (!string.IsNullOrEmpty(taskId) && job.TaskId == null)
            job.TaskId = taskId;

        Domain.Models.Spool? spool = null;
        if (gcodeState == "FINISH" && !job.FilamentDeducted
            && trayDeductions is { Count: > 0 })
        {
            job.GramsUsed = trayDeductions.Sum(d => d.Grams);
            job.FilamentDeducted = true;
            job.EstimatedGrams ??= job.GramsUsed;

            // Primary spool = the tray that used the most filament (UI/history still has one SpoolId).
            var primary = trayDeductions.OrderByDescending(d => d.Grams).First();
            job.SpoolId = primary.SpoolId;
            spool = primary.Spool;

            // Keep color snapshots for every planned tray — not only trays that had a linked
            // spool to deduct. Otherwise Print History falls back to the primary (e.g. red)
            // icon for T1/T3/T4 when only one tray was linked.
            var priorBySlot = job.Filaments
                .Where(f => f.SlotIndex >= 0 || f.SlotIndex == 254)
                .GroupBy(f => f.SlotIndex)
                .ToDictionary(g => g.Key, g => g.First());
            var deductionByTray = trayDeductions.ToDictionary(d => d.TrayIndex);

            var traySlots = new SortedSet<int>();
            foreach (var t in EnumerateActiveJobTrays(job))
                traySlots.Add(t);
            foreach (var d in trayDeductions)
                traySlots.Add(d.TrayIndex);

            job.Filaments.Clear();
            foreach (var trayIndex in traySlots)
            {
                if (deductionByTray.TryGetValue(trayIndex, out var deduction))
                {
                    await DeductFromSpoolAsync(deduction.SpoolId, deduction.Grams);
                    MarkJobTrayActive(job, deduction.TrayIndex);
                    SetJobTrayWeight(job, deduction.TrayIndex, deduction.Grams);
                    job.Filaments.Add(new PrintJobFilament
                    {
                        Id = Guid.NewGuid(),
                        PrintJobId = job.Id,
                        SpoolId = deduction.SpoolId,
                        ColorName = deduction.Spool.ColorName,
                        ColorHex = deduction.Spool.ColorHex,
                        Material = deduction.Spool.Material,
                        GramsUsed = deduction.Grams,
                        SlotIndex = deduction.TrayIndex,
                    });
                    continue;
                }

                priorBySlot.TryGetValue(trayIndex, out var prior);
                var slotGrams = GetJobTrayWeight(job, trayIndex) ?? prior?.GramsUsed ?? 0f;
                if (slotGrams <= 0) continue;

                job.Filaments.Add(new PrintJobFilament
                {
                    Id = Guid.NewGuid(),
                    PrintJobId = job.Id,
                    SpoolId = prior?.SpoolId,
                    ColorName = prior?.ColorName,
                    ColorHex = prior?.ColorHex,
                    Material = prior?.Material,
                    GramsUsed = slotGrams,
                    SlotIndex = trayIndex,
                });
            }
        }
        else if (gcodeState == "FINISH" && grams.HasValue && !job.FilamentDeducted)
        {
            // Single-spool / no per-tray deduction list. Never dump a multi-tray plate
            // total onto one primary spool — deduct each tray's assigned spool instead.
            var printer = await printerRepository.GetByIdAsync(printerId);
            var map = printer is not null ? CaptureTraySpoolMap(printer, job) : new Dictionary<int, Guid>();

            // Ensure filament rows exist for every active tray with weight.
            if (job.Filaments.Count == 0 && printer is not null)
            {
                foreach (var trayIndex in EnumerateActiveJobTrays(job))
                {
                    var slotGrams = GetJobTrayWeight(job, trayIndex) ?? 0f;
                    if (slotGrams <= 0) continue;
                    Domain.Models.Spool? traySpool = null;
                    if (map.TryGetValue(trayIndex, out var sid))
                        traySpool = await spoolRepository.GetByIdAsync(sid);
                    var (mqttColorName, mqttColorHex, mqttMaterial) = GetTrayMqttHint(printer, trayIndex);
                    job.Filaments.Add(new PrintJobFilament
                    {
                        Id = Guid.NewGuid(),
                        PrintJobId = job.Id,
                        SpoolId = traySpool?.Id,
                        ColorName = traySpool?.ColorName ?? mqttColorName,
                        ColorHex = traySpool?.ColorHex ?? mqttColorHex,
                        Material = traySpool?.Material ?? mqttMaterial,
                        GramsUsed = slotGrams,
                        SlotIndex = trayIndex,
                    });
                }
            }

            // Attach any missing spool links from the printer tray map, then deduct each.
            foreach (var f in job.Filaments)
            {
                if (f.SpoolId is not null || !map.TryGetValue(f.SlotIndex, out var sid)) continue;
                var linked = await spoolRepository.GetByIdAsync(sid);
                if (linked is null) continue;
                f.SpoolId = linked.Id;
                f.ColorName ??= linked.ColorName;
                f.ColorHex ??= linked.ColorHex;
                f.Material ??= linked.Material;
            }

            // Deduct every filament row that has a spool — one tray → one spool → its grams.
            var deducted = 0f;
            Domain.Models.Spool? heaviest = null;
            var heaviestGrams = -1f;
            foreach (var f in job.Filaments.Where(f => f.GramsUsed > 0 && f.SpoolId is not null)
                         .OrderBy(f => f.SlotIndex))
            {
                var updated = await DeductFromSpoolAsync(f.SpoolId, f.GramsUsed);
                if (updated is null) continue;
                deducted += f.GramsUsed;
                if (f.GramsUsed > heaviestGrams)
                {
                    heaviestGrams = f.GramsUsed;
                    heaviest = updated;
                }
            }

            var multiTray = EnumerateActiveJobTrays(job).Count() > 1
                            || job.Filaments.Count(f => f.GramsUsed > 0) > 1;

            if (deducted > 0)
            {
                job.GramsUsed = deducted;
                job.SpoolId = heaviest?.Id ?? job.SpoolId;
                spool = heaviest;
            }
            else if (!multiTray)
            {
                job.GramsUsed = grams.Value;
                spool = await DeductFromSpoolAsync(job.SpoolId, grams.Value);
            }
            else
            {
                job.GramsUsed = job.Filaments.Where(f => f.GramsUsed > 0).Sum(f => f.GramsUsed);
                if (job.GramsUsed <= 0)
                {
                    job.GramsUsed = EnumerateActiveJobTrays(job)
                        .Select(t => GetJobTrayWeight(job, t) ?? 0f)
                        .Where(g => g > 0)
                        .DefaultIfEmpty(grams.Value)
                        .Sum();
                }
                if (job.SpoolId.HasValue)
                    spool = await spoolRepository.GetByIdAsync(job.SpoolId.Value);
            }

            job.FilamentDeducted = true;
            job.EstimatedGrams ??= job.GramsUsed;
        }
        else if (gcodeState == "FINISH" && job.FilamentDeducted)
        {
            logger.LogInformation("Filament already deducted for job {Id} — skipping duplicate deduction", job.Id);
            spool = job.SpoolId.HasValue ? await spoolRepository.GetByIdAsync(job.SpoolId.Value) : null;
        }
        else if (gcodeState is "FAILED" or "CANCELLED")
        {
            // Pull cloud tray plan into Tray*Active / Tray*Weight (same HA print_weight source)
            // so History still shows icons + planned grams. Never deduct inventory.
            var printer = await printerRepository.GetByIdAsync(printerId);
            if (printer is not null)
                await EnsureFailedJobTraySnapshotAsync(job, printer, taskId);

            ClearPredictedTrayUsage(job);
            job.EstimatedFinishTime = null;
            if (job.SpoolId.HasValue)
                spool = await spoolRepository.GetByIdAsync(job.SpoolId.Value);
        }
        else if (job.SpoolId.HasValue)
        {
            spool = await spoolRepository.GetByIdAsync(job.SpoolId.Value);
        }

        // Finished prints also drop the leftover ETA so duration is always actual elapsed.
        if (gcodeState == "FINISH")
            job.EstimatedFinishTime = null;

        await printJobRepository.UpdateAsync(job);

        if (fileNameJustLearned && job.PrintFileName != null)
            await activityService.TryBackfillDescriptionAsync(printerId, "PrintStarted", $"printing - {job.PrintFileName}");

        var printerForActivity = await printerRepository.GetByIdAsync(printerId);
        var printerNameForActivity = printerForActivity?.Name ?? "Unknown printer";

        if (gcodeState == "FINISH")
        {
            var gramsText = grams.HasValue ? $" — {grams.Value:F1}g used" : string.Empty;
            await activityService.LogAsync(
                "PrintCompleted", "Completed", "Printer", printerNameForActivity, printerId,
                $"{job.PrintFileName ?? "unnamed print"}{gramsText}", "ti-check",
                await BuildPrintSnapshotAsync(printerForActivity, spool, printJobId: job.Id));
        }
        else if (gcodeState is "FAILED" or "CANCELLED")
        {
            await activityService.LogAsync(
                gcodeState == "FAILED" ? "PrintFailed" : "PrintCancelled",
                gcodeState == "FAILED" ? "Failed" : "Cancelled",
                "Printer", printerNameForActivity, printerId,
                $"{(gcodeState == "FAILED" ? "failed" : "cancelled")}: {job.PrintFileName ?? "unnamed print"}",
                gcodeState == "FAILED" ? "ti-alert-circle" : "ti-ban",
                await BuildPrintSnapshotAsync(printerForActivity, spool, printJobId: job.Id));
        }

        logger.LogInformation("Print job {Id} closed — status: {Status}, grams: {Grams}",
            job.Id, job.Status, grams ?? 0);
    }

    /// <summary>
    /// On fail/cancel: do not deduct inventory. Keep cloud/plan tray weights + Active flags
    /// so Print History can show T1/T3/T4 icons and planned grams (GramsUsed stays 0).
    /// </summary>
    private static void ClearPredictedTrayUsage(PrintJob job)
    {
        job.GramsUsed = 0;
        // Keep Tray*Weight / filament GramsUsed / Tray*Active / EstimatedGrams — that is the
        // slicer/cloud plan (HA print_weight). Only actual inventory deduction is skipped.
    }

    /// <summary>
    /// On fail/cancel, persist HA-style cloud tray grams onto the job when missing so the
    /// PrintJobs row has Tray*Active + Tray*Weight for History icons/grams.
    /// </summary>
    private async Task EnsureFailedJobTraySnapshotAsync(PrintJob job, Printer printer, string? mqttTaskId)
    {
        if (!printer.HasAms) return;

        var hasWeights = EnumerateActiveJobTrays(job).Any(t => GetJobTrayWeight(job, t) is > 0)
                         || job.Filaments.Any(f => f.GramsUsed > 0);

        Dictionary<int, float>? trayGrams = null;
        if (!string.IsNullOrEmpty(printer.SerialNumber) && !string.IsNullOrEmpty(printer.CloudToken))
        {
            var usage = await cloudTaskService.GetLastTaskUsageAsync(
                printer.SerialNumber, printer.CloudToken, mqttTaskId ?? job.TaskId, CloudTitleHint(null, job));
            usage ??= await cloudTaskService.GetActiveTaskUsageAsync(
                printer.SerialNumber, printer.CloudToken, mqttTaskId ?? job.TaskId, CloudTitleHint(null, job));
            if (usage is { TrayGramsByIndex.Count: > 0 })
                trayGrams = usage.TrayGramsByIndex.ToDictionary(kv => kv.Key, kv => kv.Value);
            else if (usage is { TotalGrams: > 0 } && !hasWeights)
                job.EstimatedGrams ??= usage.TotalGrams;
        }

        if (trayGrams is { Count: > 0 } && (!hasWeights || string.IsNullOrEmpty(job.AmsMapping)))
        {
            var map = CaptureTraySpoolMap(printer, job);
            await ApplyEstimatedTrayGramsAsync(job, printer, trayGrams, map);
            logger.LogInformation(
                "Failed/cancelled job {JobId}: applied cloud tray plan {Total:F2}g across {Count} tray(s)",
                job.Id, job.EstimatedGrams, trayGrams.Count);
            return;
        }

        // No cloud map — still mark Active + filament color rows from whatever we know.
        var trays = new SortedSet<int>();
        foreach (var t in EnumerateActiveJobTrays(job)) trays.Add(t);
        foreach (var t in ParseStoredAmsMapping(job.AmsMapping)) trays.Add(t);
        foreach (var f in job.Filaments)
        {
            if (f.SlotIndex is >= 0 and <= 3 || f.SlotIndex == 254)
                trays.Add(f.SlotIndex);
        }
        foreach (var t in statusService.GetAmsTraysUsed(job.PrinterId)) trays.Add(t);

        if (trays.Count == 0) return;

        foreach (var trayIndex in trays)
            MarkJobTrayActive(job, trayIndex);

        var spoolMap = CaptureTraySpoolMap(printer, job);
        var bySlot = job.Filaments
            .Where(f => f.SlotIndex >= 0 || f.SlotIndex == 254)
            .GroupBy(f => f.SlotIndex)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var trayIndex in trays)
        {
            if (bySlot.ContainsKey(trayIndex)) continue;
            Domain.Models.Spool? spool = null;
            if (spoolMap.TryGetValue(trayIndex, out var sid))
                spool = await spoolRepository.GetByIdAsync(sid);
            var (mqttColorName, mqttColorHex, mqttMaterial) = GetTrayMqttHint(printer, trayIndex);
            job.Filaments.Add(new PrintJobFilament
            {
                Id = Guid.NewGuid(),
                PrintJobId = job.Id,
                SpoolId = spool?.Id,
                ColorName = spool?.ColorName ?? mqttColorName,
                ColorHex = spool?.ColorHex ?? mqttColorHex,
                Material = spool?.Material ?? mqttMaterial,
                GramsUsed = GetJobTrayWeight(job, trayIndex) ?? 0f,
                SlotIndex = trayIndex,
            });
        }
    }

    private async Task<Domain.Models.Spool?> DeductFromSpoolAsync(Guid? spoolId, float grams)
    {
        if (spoolId == null)
        {
            logger.LogWarning("Print finished but no spool linked to job — skipping deduction");
            return null;
        }

        var spool = await spoolRepository.GetByIdAsync(spoolId.Value);
        if (spool == null)
        {
            logger.LogWarning("Linked spool {SpoolId} not found — skipping deduction", spoolId);
            return null;
        }

        spool.CurrentWeightG = Math.Max(0, spool.CurrentWeightG - grams);
        await spoolRepository.UpdateAsync(spool);
        logger.LogInformation("Deducted {Grams}g from spool {SpoolId}. Remaining: {Weight}g",
            grams, spool.Id, spool.CurrentWeightG);
        return spool;
    }

    private async Task<float?> ResolveGramsAsync(Guid printerId, string? fileName, string? mqttTaskId = null)
    {
        var printer = await printerRepository.GetByIdAsync(printerId);
        if (printer is null) return null;

        // Cloud printer: query Bambu task API — returns grams directly, no FTP needed
        if (printer.Protocol == "mqtt_cloud")
        {
            if (string.IsNullOrEmpty(printer.SerialNumber) || string.IsNullOrEmpty(printer.CloudToken))
            {
                logger.LogWarning("Cloud printer {PrinterId} has no serial/token — cannot query task API", printerId);
                return null;
            }

            // Prefer the taskId from MQTT; fall back to the one stored on the active job
            var taskId = mqttTaskId;
            if (taskId == null)
            {
                var (job, _) = await ResolveJobAsync(null, printerId);
                taskId = job?.TaskId;
            }

            logger.LogInformation("Cloud printer {PrinterId} — querying Bambu task API, taskId='{TaskId}', file='{File}'",
                printerId, taskId, fileName);
            return await cloudTaskService.GetLastTaskGramsAsync(printer.SerialNumber, printer.CloudToken, taskId, fileName);
        }

        // LAN printer: FTP download + gcode parse — requires a file name
        if (string.IsNullOrEmpty(fileName)) return null;

        if (string.IsNullOrEmpty(printer.IpAddress) || string.IsNullOrEmpty(printer.AccessCode))
        {
            logger.LogWarning("LAN printer {PrinterId} has no IP/access code — cannot FTP for filament data", printerId);
            return null;
        }

        var fileBytes = await ftpService.DownloadPrintFileAsync(printer.IpAddress, printer.AccessCode, fileName);
        if (fileBytes is null) return null;

        var mm = gcodeParser.ParseFilamentUsedMm(fileBytes, fileName);
        if (mm is null)
        {
            logger.LogWarning("Could not parse filament mm from '{File}'", fileName);
            return null;
        }

        var (lanJob, _) = await ResolveJobAsync(mqttTaskId, printerId);
        var firstSpoolId = printer.Tray1SpoolId ?? printer.Tray2SpoolId ?? printer.Tray3SpoolId
                           ?? printer.Tray4SpoolId ?? printer.ExtraSpoolId;
        var spool = lanJob?.SpoolId != null
            ? await spoolRepository.GetByIdAsync(lanJob.SpoolId.Value)
            : firstSpoolId.HasValue ? await spoolRepository.GetByIdAsync(firstSpoolId.Value) : null;
        if (spool is null) return null;

        return MmToGrams(mm.Value, spool);
    }

    private static float MmToGrams(float mm, Domain.Models.Spool spool)
    {
        var density = spool.Density ?? MaterialDensityFallback(spool.Material);
        var radius = 1.75f / 2.0;
        return (float)(Math.PI * radius * radius * mm * density / 1000.0);
    }

    private static float MaterialDensityFallback(string material) =>
        material.ToLowerInvariant() switch
        {
            "pla"           => 1.24f,
            "petg"          => 1.27f,
            "abs"           => 1.05f,
            "asa"           => 1.07f,
            "tpu"           => 1.21f,
            "pc"            => 1.20f,
            "nylon" or "pa" => 1.08f,
            _               => 1.24f
        };
}
