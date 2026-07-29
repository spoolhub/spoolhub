using Application.DTOs;
using Application.Interfaces;
using Application.Services;
using Domain.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Test;

public class MqttMessageProcessorTests
{
    private readonly ISpoolRepository _spoolRepo = Substitute.For<ISpoolRepository>();
    private readonly IPrintJobRepository _printJobRepo = Substitute.For<IPrintJobRepository>();
    private readonly IPrinterRepository _printerRepo = Substitute.For<IPrinterRepository>();
    private readonly IPrinterStatusService _statusService = Substitute.For<IPrinterStatusService>();
    private readonly IPrinterStatusPusher _statusPusher = Substitute.For<IPrinterStatusPusher>();
    private readonly IActivityService _activity = Substitute.For<IActivityService>();
    private readonly IBambuFtpService _ftpService = Substitute.For<IBambuFtpService>();
    private readonly IGcodeParserService _gcodeParser = Substitute.For<IGcodeParserService>();
    private readonly IBambuCloudTaskService _cloudTaskService = Substitute.For<IBambuCloudTaskService>();
    private readonly MqttMessageProcessor _sut;

    public MqttMessageProcessorTests()
    {
        var printerNotifier = Substitute.For<IPrinterRealtimeNotifier>();
        var amsSync = new AmsMqttSyncService(_printerRepo, _spoolRepo, printerNotifier, NullLogger<AmsMqttSyncService>.Instance);
        _statusService.GetAmsTraysUsed(Arg.Any<Guid>()).Returns(Array.Empty<int>());
        _statusService.GetAmsMapping(Arg.Any<Guid>()).Returns(Array.Empty<int>());

        // Finish deduction uses atomic DeductWeightAsync — mirror real inventory math on mocks.
        _spoolRepo.DeductWeightAsync(Arg.Any<Guid>(), Arg.Any<float>())
            .Returns(async call =>
            {
                var id = call.ArgAt<Guid>(0);
                var grams = call.ArgAt<float>(1);
                var spool = await _spoolRepo.GetByIdAsync(id);
                if (spool is null) return null;
                spool.CurrentWeightG = Math.Max(0, spool.CurrentWeightG - grams);
                return spool;
            });

        _sut = new MqttMessageProcessor(
            _spoolRepo, _printJobRepo, _printerRepo, _statusService, _statusPusher,
            _activity, _ftpService, _gcodeParser, _cloudTaskService, amsSync,
            NullLogger<MqttMessageProcessor>.Instance);
    }

    // ── status update tests ──────────────────────────────────────────────────

    [Fact]
    public async Task ProcessAsync_WhenPayloadEmpty_DoesNotUpdateStatus()
    {
        await _sut.ProcessAsync(string.Empty, Guid.NewGuid());

        _statusService.DidNotReceive().UpdateStatus(Arg.Any<Guid>(), Arg.Any<PrinterStatus>());
    }

    [Fact]
    public async Task ProcessAsync_WhenNoPrintProperty_DoesNotUpdateStatus()
    {
        await _sut.ProcessAsync("{\"other\":{}}", Guid.NewGuid());

        _statusService.DidNotReceive().UpdateStatus(Arg.Any<Guid>(), Arg.Any<PrinterStatus>());
    }

    [Fact]
    public async Task ProcessAsync_WhenNoGcodeStateAndNoTemps_DoesNotUpdateStatus()
    {
        await _sut.ProcessAsync("{\"print\":{\"mc_percent\":50}}", Guid.NewGuid());

        _statusService.DidNotReceive().UpdateStatus(Arg.Any<Guid>(), Arg.Any<PrinterStatus>());
    }

    [Fact]
    public async Task ProcessAsync_UpdatesStatusForRunningMessage()
    {
        await _sut.ProcessAsync(RunningPayload(), Guid.NewGuid());

        _statusService.Received(1).UpdateStatus(Arg.Any<Guid>(), Arg.Is<PrinterStatus>(s => s.GcodeState == "RUNNING"));
    }

    [Fact]
    public async Task ProcessAsync_PushesStatusForRunningMessage()
    {
        await _sut.ProcessAsync(RunningPayload(), Guid.NewGuid());

        await _statusPusher.Received(1).PushAsync(Arg.Any<PrinterStatus>());
    }

    [Fact]
    public async Task ProcessAsync_RoundsTemperaturesToWholeNumbers()
    {
        var payload = "{\"print\":{\"gcode_state\":\"RUNNING\",\"nozzle_temper\":219.83,\"bed_temper\":44.69}}";

        await _sut.ProcessAsync(payload, Guid.NewGuid());

        _statusService.Received(1).UpdateStatus(Arg.Any<Guid>(), Arg.Is<PrinterStatus>(s =>
            s.NozzleTempC == 220f && s.BedTempC == 45f));
    }

    [Fact]
    public async Task ProcessAsync_WhenMqttReportsAms_SetsHasAmsTrueAndTrayRemainOnPrinter()
    {
        var printerId = Guid.NewGuid();
        var printer = BuildPrinter(printerId, hasAms: false);
        _printerRepo.GetByIdAsync(printerId).Returns(printer);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        await _sut.ProcessAsync(RunningPayload(), printerId);

        await _printerRepo.Received(1).UpdateAsync(Arg.Is<Printer>(p =>
            p.Id == printerId && p.HasAms &&
            p.Tray1Occupied &&
            p.Tray1RemainPct == 80));
    }

    [Fact]
    public async Task ProcessAsync_WhenMqttReportsAms_AndHasAmsAlreadyTrue_UpdatesTrayRemainOnly()
    {
        var printerId = Guid.NewGuid();
        var printer = BuildPrinter(printerId, hasAms: true);
        printer.Tray1RemainPct = 90;
        _printerRepo.GetByIdAsync(printerId).Returns(printer);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        await _sut.ProcessAsync(RunningPayload(), printerId);

        await _printerRepo.Received(1).UpdateAsync(Arg.Is<Printer>(p =>
            p.Id == printerId && p.HasAms && p.Tray1RemainPct == 80));
    }

    [Fact]
    public async Task ProcessAsync_WhenMqttHasNoAms_DoesNotSetHasAms()
    {
        var printerId = Guid.NewGuid();
        var printer = BuildPrinter(printerId, hasAms: false);
        _printerRepo.GetByIdAsync(printerId).Returns(printer);

        var payload = "{\"print\":{\"gcode_state\":\"RUNNING\",\"nozzle_temper\":220,\"bed_temper\":65}}";
        await _sut.ProcessAsync(payload, printerId);

        await _printerRepo.DidNotReceive().UpdateAsync(Arg.Any<Printer>());
    }

    [Fact]
    public async Task ProcessAsync_WhenMessageMissingFields_KeepsPreviousValues()
    {
        var printerId = Guid.NewGuid();
        var prev = new PrinterStatus("RUNNING", 42, 60, "test.gcode", 10, 100, 220f, 65f, DateTime.UtcNow);
        _statusService.GetStatus(printerId).Returns(prev);

        var payload = "{\"print\":{\"nozzle_temper\":221,\"bed_temper\":65}}";
        await _sut.ProcessAsync(payload, printerId);

        _statusService.Received().UpdateStatus(printerId, Arg.Is<PrinterStatus>(s =>
            s.GcodeState == "RUNNING" &&
            s.ProgressPercent == 42 &&
            s.LayerNum == 10 &&
            s.SubtaskName == "test.gcode"));
    }

    // ── file-name resolution tests ───────────────────────────────────────────

    [Fact]
    public async Task ProcessAsync_WhenSubtaskNameIsProfileString_UsesGcodeFileInstead()
    {
        var printerId = Guid.NewGuid();
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        var payload = "{\"print\":{\"gcode_state\":\"RUNNING\",\"nozzle_temper\":220,\"bed_temper\":65," +
                      "\"subtask_name\":\"0.2mm layer, 2 walls, 15% infill\"," +
                      "\"gcode_file\":\"/data/Metadata/my_actual_model.gcode\"}}";

        await _sut.ProcessAsync(payload, printerId);

        await _printJobRepo.Received(1).CreateAsync(Arg.Is<PrintJob>(j =>
            j.PrintFileName == "my_actual_model.gcode"));
    }

    [Fact]
    public async Task ProcessAsync_WhenSubtaskNameIsNormalFileName_UsesItDirectly()
    {
        var printerId = Guid.NewGuid();
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        var payload = "{\"print\":{\"gcode_state\":\"RUNNING\",\"nozzle_temper\":220,\"bed_temper\":65," +
                      "\"subtask_name\":\"Dragon_articulated_v5\"," +
                      "\"gcode_file\":\"/data/Metadata/something_else.gcode\"}}";

        await _sut.ProcessAsync(payload, printerId);

        await _printJobRepo.Received(1).CreateAsync(Arg.Is<PrintJob>(j =>
            j.PrintFileName == "Dragon_articulated_v5"));
    }

    // ── RUNNING lifecycle tests ──────────────────────────────────────────────

    [Fact]
    public async Task ProcessAsync_WhenStateTransitionsToRunning_OpensNewPrintJob()
    {
        var printerId = Guid.NewGuid();
        var spool = BuildSpool();
        var printer = BuildPrinter(printerId, hasAms: true, tray1SpoolId: spool.Id);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printerRepo.GetByIdAsync(printerId).Returns(printer);
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        await _sut.ProcessAsync(RunningPayload(), printerId);

        await _printJobRepo.Received(1).CreateAsync(Arg.Is<PrintJob>(j =>
            j.PrinterId == printerId &&
            j.SpoolId == spool.Id &&
            j.Status == PrintJobStatus.Running));
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_AlreadyHasOpenJob_DoesNotCreateDuplicate()
    {
        var printerId = Guid.NewGuid();
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(RunningPayload(), printerId);

        await _printJobRepo.DidNotReceive().CreateAsync(Arg.Any<PrintJob>());
    }

    [Fact]
    public async Task ProcessAsync_WhenStateIsRunning_DoesNotDeductFromSpool()
    {
        await _sut.ProcessAsync(RunningPayload(), Guid.NewGuid());

        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    // ── FINISH lifecycle tests ───────────────────────────────────────────────

    [Fact]
    public async Task ProcessAsync_WhenFinish_DeductsFromLinkedSpool()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 500);
        SetupFtpChain(printerId, filamentMm: 50000f);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetActiveAsync().Returns(spool);
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.True(spool.CurrentWeightG < 500, "Spool weight should have been reduced after print");
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_AmsOnlyDeduction_WorksWithoutFtp()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 1000);
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = string.Empty,
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = spool.Id
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());
        // Snapshot: remain=80 before print. FinishPayload has remain=65 → delta=15%
        _statusService.GetAmsSnapshot(printerId).Returns(new AmsSnapshot(
            new Dictionary<string, int> { ["unit_0_tray_0"] = 80 }, DateTime.UtcNow));

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.True(spool.CurrentWeightG < 1000, "AMS-only path should deduct from spool");
        var expectedDeduction = 15f / 100f * 1000f;
        Assert.Equal(1000f - expectedDeduction, spool.CurrentWeightG);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_FloorsWeightAtZero()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 1);
        SetupFtpChain(printerId, filamentMm: 10_000_000f);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetActiveAsync().Returns(spool);
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.Equal(0, spool.CurrentWeightG);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_AmsRemainUnchanged_NoDeduction()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 500);
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = string.Empty,
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = spool.Id
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());
        _statusService.GetAmsSnapshot(printerId).Returns(new AmsSnapshot(
            new Dictionary<string, int> { ["unit_0_tray_0"] = 80 }, DateTime.UtcNow));

        await _sut.ProcessAsync(FinishPayloadNoAms(), printerId);

        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_UpdatesOpenJobToFinished()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 500);
        SetupFtpChain(printerId, filamentMm: 50000f);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetActiveAsync().Returns(spool);
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        await _sut.ProcessAsync(FinishPayload(), printerId);

        await _printJobRepo.Received(1).UpdateAsync(Arg.Is<PrintJob>(j =>
            j.PrinterId == printerId &&
            j.GramsUsed > 0 &&
            j.Status == PrintJobStatus.Finished &&
            j.FinishedAt != null));
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_NoSpoolLinked_SkipsDeduction()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool();
        SetupFtpChain(printerId, filamentMm: 50000f);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spoolId: null));
        _spoolRepo.GetActiveAsync().Returns(spool);

        await _sut.ProcessAsync(FinishPayload(), printerId);

        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_FtpFails_AmsFallbackDeductsFromSpool()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 500);
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = string.Empty,
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = spool.Id
        });
        _ftpService.DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns((byte[]?)null);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());
        // Snapshot: remain=80 before print. FinishPayload has remain=65 → delta=15%
        _statusService.GetAmsSnapshot(printerId).Returns(new AmsSnapshot(
            new Dictionary<string, int> { ["unit_0_tray_0"] = 80 }, DateTime.UtcNow));

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.True(spool.CurrentWeightG < 500, "AMS remain fallback should deduct from spool when FTP fails");
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_AmsDeductsFromUsedTrayNotJobSpool()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        var tray1Spool = BuildSpool(weight: 1000);
        var tray3Spool = BuildSpool(weight: 2000);

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = string.Empty,
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = tray1Spool.Id,
            Tray3SpoolId = tray3Spool.Id
        });

        // Job is linked to tray 1 spool, but AMS remain delta indicates tray 3 was used.
        var job = BuildRunningJob(printerId, tray1Spool.Id);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray1Spool.Id).Returns(tray1Spool);
        _spoolRepo.GetByIdAsync(tray3Spool.Id).Returns(tray3Spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        // Snapshot: tray 3 (slot index 2) had remain=80 before print.
        // FinishPayloadTray3Used has remain=65 → delta=15% → 15% of tray3Spool should be deducted.
        _statusService.GetAmsSnapshot(printerId).Returns(new AmsSnapshot(
            new Dictionary<string, int> { ["unit_0_tray_2"] = 80 }, DateTime.UtcNow));

        await _sut.ProcessAsync(FinishPayloadTray3Used(), printerId);

        var expectedTray3Remaining = 2000f - (15f / 100f * 2000f);
        Assert.Equal(expectedTray3Remaining, tray3Spool.CurrentWeightG);
        Assert.Equal(1000f, tray1Spool.CurrentWeightG);
        Assert.Equal(tray3Spool.Id, job.SpoolId);
        Assert.Equal(15f / 100f * 2000f, job.GramsUsed);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_AmsDeductsMultipleTraysSeparately()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        // Tray 1: 1% of 1200g = 12g. Tray 3: 15% of 1000g = 150g.
        var tray1Spool = BuildSpool(weight: 1200);
        var tray3Spool = BuildSpool(weight: 1000);

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = string.Empty,
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = tray1Spool.Id,
            Tray3SpoolId = tray3Spool.Id
        });

        var job = BuildRunningJob(printerId, tray1Spool.Id);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray1Spool.Id).Returns(tray1Spool);
        _spoolRepo.GetByIdAsync(tray3Spool.Id).Returns(tray3Spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        _statusService.GetAmsTraysUsed(printerId).Returns(new[] { 0, 2 });
        _statusService.GetAmsSnapshot(printerId).Returns(new AmsSnapshot(
            new Dictionary<string, int>
            {
                ["unit_0_tray_0"] = 100,
                ["unit_0_tray_2"] = 100,
            }, DateTime.UtcNow));

        await _sut.ProcessAsync(FinishPayloadTray1AndTray3Used(), printerId);

        Assert.Equal(1200f - 12f, tray1Spool.CurrentWeightG);
        Assert.Equal(1000f - 150f, tray3Spool.CurrentWeightG);
        Assert.Equal(162f, job.GramsUsed);
        Assert.Equal(tray3Spool.Id, job.SpoolId); // primary = largest usage
        Assert.Equal(2, job.Filaments.Count);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0 && f.SpoolId == tray1Spool.Id && f.GramsUsed == 12f);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 2 && f.SpoolId == tray3Spool.Id && f.GramsUsed == 150f);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_LanSliceInfo_DeductsPerMappedTray()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        var tray1Spool = BuildSpool(weight: 1000);
        var tray4Spool = BuildSpool(weight: 1000);

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = "192.168.1.50",
            AccessCode = "12345678",
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = tray1Spool.Id,
            Tray4SpoolId = tray4Spool.Id
        });

        var job = BuildRunningJob(printerId, tray1Spool.Id);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray1Spool.Id).Returns(tray1Spool);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        // Filament 1 → tray 0 (12g), filament 2 → tray 3 (150g) — HA-style mapping.
        _statusService.GetAmsMapping(printerId).Returns(new[] { 0, 3 });
        _ftpService.DownloadPrintFileAsync("192.168.1.50", "12345678", "test.gcode")
            .Returns(new byte[] { 1, 2, 3 });
        _gcodeParser.ParseSliceInfoFilamentUsage(Arg.Any<byte[]>(), Arg.Any<IReadOnlyList<int>>())
            .Returns(new SliceInfoFilamentUsage(162f, new Dictionary<int, float>
            {
                [0] = 12f,
                [3] = 150f,
            }));

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.Equal(1000f - 12f, tray1Spool.CurrentWeightG);
        Assert.Equal(1000f - 150f, tray4Spool.CurrentWeightG);
        Assert.Equal(162f, job.GramsUsed);
        Assert.Equal(tray4Spool.Id, job.SpoolId);
        Assert.Equal(2, job.Filaments.Count);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_DeductsEachAssignedTraySpool()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        var white = BuildSpool(weight: 1000);
        white.ColorName = "White";
        white.ColorHex = "#FFFFFF";
        var red = BuildSpool(weight: 1000);
        red.ColorName = "Red";
        red.ColorHex = "#FF0000";
        var black = BuildSpool(weight: 1000);
        black.ColorName = "Black";
        black.ColorHex = "#161616";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Protocol = "mqtt_cloud",
            SerialNumber = "A1SERIAL",
            CloudToken = "enc",
            HasAms = true,
            Tray1SpoolId = white.Id,
            Tray3SpoolId = red.Id,
            Tray4SpoolId = black.Id,
            IpAddress = "us.mqtt.bambulab.com"
        });

        var job = BuildRunningJob(printerId, red.Id);
        // Mid-print filament snapshot (same as estimate sync).
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(), PrintJobId = job.Id, SpoolId = white.Id,
            ColorHex = white.ColorHex, GramsUsed = 0.33f, SlotIndex = 0,
        });
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(), PrintJobId = job.Id, SpoolId = red.Id,
            ColorHex = red.ColorHex, GramsUsed = 0.38f, SlotIndex = 2,
        });
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(), PrintJobId = job.Id, SpoolId = black.Id,
            ColorHex = black.ColorHex, GramsUsed = 0.14f, SlotIndex = 3,
        });
        job.Tray1Active = true;
        job.Tray3Active = true;
        job.Tray4Active = true;

        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(white.Id).Returns(white);
        _spoolRepo.GetByIdAsync(red.Id).Returns(red);
        _spoolRepo.GetByIdAsync(black.Id).Returns(black);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        _cloudTaskService.GetLastTaskUsageAsync("A1SERIAL", "enc", Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new BambuTaskFilamentUsage(0.85f, new Dictionary<int, float>
            {
                [0] = 0.33f,
                [2] = 0.38f,
                [3] = 0.14f,
            }));

        await _sut.ProcessAsync(FinishPayloadTrays1_3_4(), printerId);

        Assert.True(Math.Abs(white.CurrentWeightG - (1000f - 0.33f)) < 0.001f);
        Assert.True(Math.Abs(red.CurrentWeightG - (1000f - 0.38f)) < 0.001f);
        Assert.True(Math.Abs(black.CurrentWeightG - (1000f - 0.14f)) < 0.001f);
        Assert.True(Math.Abs(job.GramsUsed - 0.85f) < 0.001f);
        Assert.Equal(3, job.Filaments.Count);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0 && f.SpoolId == white.Id);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 2 && f.SpoolId == red.Id);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 3 && f.SpoolId == black.Id);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_UsesPrinterTrayColumnsAndJobWeights()
    {
        // No cloud tray map on finish — deduct from Printers.TrayNSpoolId using job Tray*Weight.
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        var white = BuildSpool(weight: 1000);
        white.ColorName = "White";
        var red = BuildSpool(weight: 1000);
        red.ColorName = "Red";
        var black = BuildSpool(weight: 1000);
        black.ColorName = "Black";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Protocol = "mqtt_cloud",
            SerialNumber = "A1SERIAL",
            CloudToken = "enc",
            HasAms = true,
            Tray1SpoolId = white.Id,
            Tray3SpoolId = red.Id,
            Tray4SpoolId = black.Id,
            IpAddress = "us.mqtt.bambulab.com"
        });

        var job = BuildRunningJob(printerId, red.Id);
        job.TaskId = "finish-tray-map";
        job.EstimatedGrams = 0.85f;
        job.AmsMapping = "0,2,3";
        job.Tray1Active = true;
        job.Tray1Weight = 0.33f;
        job.Tray3Active = true;
        job.Tray3Weight = 0.38f;
        job.Tray4Active = true;
        job.Tray4Weight = 0.14f;

        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("finish-tray-map").Returns(job);
        _spoolRepo.GetByIdAsync(white.Id).Returns(white);
        _spoolRepo.GetByIdAsync(red.Id).Returns(red);
        _spoolRepo.GetByIdAsync(black.Id).Returns(black);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        // Cloud returns nothing — must use job Tray*Weight + printer tray columns.
        _cloudTaskService.GetLastTaskUsageAsync("A1SERIAL", "enc", Arg.Any<string?>(), Arg.Any<string?>())
            .Returns((BambuTaskFilamentUsage?)null);

        await _sut.ProcessAsync(
            "{\"print\":{\"gcode_state\":\"FINISH\",\"task_id\":\"finish-tray-map\",\"subtask_name\":\"2-Tone.3mf\",\"mc_percent\":100,\"mc_remaining_time\":0,\"nozzle_temper\":25,\"bed_temper\":25,\"ams\":{\"tray_now\":\"255\",\"ams\":[{\"id\":\"0\",\"tray\":[]}]}}}",
            printerId);

        Assert.True(Math.Abs(white.CurrentWeightG - (1000f - 0.33f)) < 0.001f);
        Assert.True(Math.Abs(red.CurrentWeightG - (1000f - 0.38f)) < 0.001f);
        Assert.True(Math.Abs(black.CurrentWeightG - (1000f - 0.14f)) < 0.001f);
        Assert.True(Math.Abs(job.GramsUsed - 0.85f) < 0.001f);
        Assert.True(job.FilamentDeducted);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0 && f.SpoolId == white.Id && Math.Abs(f.GramsUsed - 0.33f) < 0.001f);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 2 && f.SpoolId == red.Id && Math.Abs(f.GramsUsed - 0.38f) < 0.001f);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 3 && f.SpoolId == black.Id && Math.Abs(f.GramsUsed - 0.14f) < 0.001f);
    }

    [Fact]
    public async Task ProcessAsync_WhenTrayEmptiesMidPrint_ClosesRealSpoolSegment_ThenFinishSplitsDeduction()
    {
        // T1 had 300g left, job planned 400g → empty mid-print, refill, finish.
        // Deduct 300g from emptied spool + 100g from refill; History keeps both filament rows.
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        var emptied = BuildSpool(weight: 300);
        emptied.ColorName = "Jade";
        emptied.ColorHex = "#00A86B";
        var refill = BuildSpool(weight: 1000);
        refill.ColorName = "White";
        refill.ColorHex = "#FFFFFF";

        var printer = new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray1SpoolId = emptied.Id,
            Tray1Occupied = true,
            Tray1RemainPct = 30,
            IpAddress = "192.168.1.50",
        };
        _printerRepo.GetByIdAsync(printerId).Returns(printer);

        var job = BuildRunningJob(printerId, emptied.Id);
        job.Tray1Active = true;
        job.Tray1Weight = 400f;
        job.EstimatedGrams = 400f;
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = job.Id,
            SpoolId = emptied.Id,
            ColorName = emptied.ColorName,
            ColorHex = emptied.ColorHex,
            GramsUsed = 400f,
            SlotIndex = 0,
        });

        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.UpdateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());
        _spoolRepo.GetByIdAsync(emptied.Id).Returns(emptied);
        _spoolRepo.GetByIdAsync(refill.Id).Returns(refill);

        await _sut.ProcessAsync(
            """{"print":{"gcode_state":"RUNNING","mc_percent":55,"mc_remaining_time":40,"nozzle_temper":220,"bed_temper":65,"ams":{"tray_now":"0","tray_exist_bits":"0","ams":[{"id":"0","tray":[{"id":"0","remain":-1,"tag_uid":"0000000000000000"},{"id":"1","remain":-1},{"id":"2","remain":-1},{"id":"3","remain":-1}]}]}}}""",
            printerId);

        Assert.Null(printer.Tray1SpoolId);
        Assert.Contains(job.Filaments, f =>
            f.SlotIndex == 0 && f.SpoolId == emptied.Id && Math.Abs(f.GramsUsed - 300f) < 0.01f);
        Assert.True(Math.Abs((job.Tray1Weight ?? -1f) - 100f) < 0.01f);
        Assert.False(job.FilamentDeducted);
        Assert.True(Math.Abs(emptied.CurrentWeightG - 300f) < 0.01f);

        // AMS auto-refill / manual swap loads a different spool into T1, then print finishes.
        printer.Tray1SpoolId = refill.Id;
        printer.Tray1Occupied = true;
        printer.Tray1RemainPct = 90;

        await _sut.ProcessAsync(
            """{"print":{"gcode_state":"FINISH","subtask_name":"test.gcode","nozzle_temper":25,"bed_temper":25,"ams":{"tray_exist_bits":"1","ams":[{"id":"0","tray":[{"id":"0","remain":90,"tag_uid":"0000000000000000"},{"id":"1","remain":-1},{"id":"2","remain":-1},{"id":"3","remain":-1}]}]}}}""",
            printerId);

        Assert.True(Math.Abs(emptied.CurrentWeightG - 0f) < 0.01f);
        Assert.True(Math.Abs(refill.CurrentWeightG - 900f) < 0.01f);
        Assert.True(Math.Abs(job.GramsUsed - 400f) < 0.01f);
        Assert.True(job.FilamentDeducted);
        Assert.Contains(job.Filaments, f =>
            f.SlotIndex == 0 && f.SpoolId == emptied.Id && Math.Abs(f.GramsUsed - 300f) < 0.01f);
        Assert.Contains(job.Filaments, f =>
            f.SlotIndex == 0 && f.SpoolId == refill.Id && Math.Abs(f.GramsUsed - 100f) < 0.01f);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_KeepsFilamentColorsForUnlinkedTrays()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        // Only T3 (slot 2) is linked in SpoolHub — T1/T4 rely on MQTT color hints.
        var tray3Spool = BuildSpool(weight: 1000);
        tray3Spool.ColorName = "Red";
        tray3Spool.ColorHex = "#FF0000";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            SerialNumber = "A1SERIAL",
            CloudToken = "enc",
            HasAms = true,
            Tray3SpoolId = tray3Spool.Id,
            Tray1MqttColorName = "Black",
            Tray1MqttColorHex = "#161616",
            Tray1MqttMaterial = "PLA",
            Tray3MqttColorName = "Red",
            Tray3MqttColorHex = "#FF0000",
            Tray3MqttMaterial = "PLA",
            Tray4MqttColorName = "White",
            Tray4MqttColorHex = "#FFFFFF",
            Tray4MqttMaterial = "PLA",
            IpAddress = "us.mqtt.bambulab.com"
        });

        var job = BuildRunningJob(printerId, tray3Spool.Id);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray3Spool.Id).Returns(tray3Spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        _cloudTaskService.GetLastTaskUsageAsync("A1SERIAL", "enc", Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new BambuTaskFilamentUsage(0.85f, new Dictionary<int, float>
            {
                [0] = 0.33f,
                [2] = 0.38f,
                [3] = 0.14f,
            }));

        await _sut.ProcessAsync(FinishPayloadTrays1_3_4(), printerId);

        Assert.Equal(3, job.Filaments.Count);
        Assert.Contains(job.Filaments, f =>
            f.SlotIndex == 0 && f.SpoolId == null && f.ColorHex == "#161616"
            && Math.Abs(f.GramsUsed - 0.33f) < 0.001f);
        Assert.Contains(job.Filaments, f =>
            f.SlotIndex == 2 && f.SpoolId == tray3Spool.Id && f.ColorHex == "#FF0000"
            && Math.Abs(f.GramsUsed - 0.38f) < 0.001f);
        Assert.Contains(job.Filaments, f =>
            f.SlotIndex == 3 && f.SpoolId == null && f.ColorHex == "#FFFFFF"
            && Math.Abs(f.GramsUsed - 0.14f) < 0.001f);
        // Job total = all tray plan grams; inventory only moves for linked spools.
        Assert.True(Math.Abs(job.GramsUsed - 0.85f) < 0.001f);
        Assert.True(Math.Abs(tray3Spool.CurrentWeightG - (1000f - 0.38f)) < 0.001f);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_CloudAmsDetailMapping_DeductsPerTray()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);

        var tray1Spool = BuildSpool(weight: 1000);
        var tray4Spool = BuildSpool(weight: 1000);

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            SerialNumber = "A1SERIAL",
            CloudToken = "enc",
            HasAms = true,
            Tray1SpoolId = tray1Spool.Id,
            Tray4SpoolId = tray4Spool.Id,
            IpAddress = "us.mqtt.bambulab.com"
        });

        var job = BuildRunningJob(printerId, tray1Spool.Id);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray1Spool.Id).Returns(tray1Spool);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        _cloudTaskService.GetLastTaskUsageAsync("A1SERIAL", "enc", Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(new BambuTaskFilamentUsage(163.26f, new Dictionary<int, float>
            {
                [0] = 12f,
                [3] = 13.26f,
            }));

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.Equal(1000f - 12f, tray1Spool.CurrentWeightG);
        Assert.Equal(1000f - 13.26f, tray4Spool.CurrentWeightG);
        Assert.Equal(25.26f, job.GramsUsed);
        await _ftpService.DidNotReceive().DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_StoresAmsMapping()
    {
        var printerId = Guid.NewGuid();
        PrintJob? created = null;
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x =>
        {
            created = x.Arg<PrintJob>();
            return created;
        });
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer { Id = printerId, HasAms = true });

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"mc_percent\":1,\"mc_remaining_time\":10,\"nozzle_temper\":220,\"bed_temper\":60,\"ams_mapping\":[3,0],\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":80}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        _statusService.Received().SaveAmsMapping(printerId, Arg.Is<IReadOnlyList<int>>(m =>
            m.Count == 2 && m[0] == 3 && m[1] == 0));
        Assert.NotNull(created);
        Assert.Equal("3,0", created!.AmsMapping);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_SyncsTrayBadgeFromTrayNowBeforeEstimate()
    {
        var printerId = Guid.NewGuid();
        var tray3Spool = BuildSpool(weight: 1000);
        tray3Spool.ColorName = "Red";
        tray3Spool.ColorHex = "#ff0000";
        var job = BuildRunningJob(printerId, tray3Spool.Id);

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray3SpoolId = tray3Spool.Id
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray3Spool.Id).Returns(tray3Spool);
        _statusService.GetAmsTraysUsed(printerId).Returns(new[] { 2 });

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"0.2mm layer, 3 walls, 15% infill.3mf\",\"mc_percent\":5,\"mc_remaining_time\":30,\"nozzle_temper\":220,\"bed_temper\":60,\"ams\":{\"tray_now\":\"2\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"2\",\"remain\":80}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Null(job.EstimatedGrams);
        Assert.True(job.Tray3Active);
        Assert.Single(job.Filaments);
        Assert.Equal(2, job.Filaments.First().SlotIndex);
        Assert.Equal(tray3Spool.Id, job.Filaments.First().SpoolId);
        await _ftpService.DidNotReceive().DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_ProfileLabelWithGcodeFile_UsesGcodeForFtpEstimate()
    {
        var printerId = Guid.NewGuid();
        var tray4Spool = BuildSpool(weight: 1000);
        var job = BuildRunningJob(printerId, tray4Spool.Id);
        // Same situation as the live printer: job title is the profile label until gcode_file arrives.
        job.PrintFileName = "0.2mm layer, 3 walls, 15% infill.3mf";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = "192.168.1.50",
            AccessCode = "12345678",
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray4SpoolId = tray4Spool.Id
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsMapping(printerId).Returns(new[] { 3 });
        _statusService.GetAmsTraysUsed(printerId).Returns(new[] { 3 });
        _ftpService.DownloadPrintFileAsync("192.168.1.50", "12345678", Arg.Any<string>())
            .Returns(new byte[] { 1 });
        _gcodeParser.ParseSliceInfoFilamentUsage(Arg.Any<byte[]>(), Arg.Any<IReadOnlyList<int>>())
            .Returns(new SliceInfoFilamentUsage(13.26f, new Dictionary<int, float> { [3] = 13.26f }));

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"0.2mm layer, 3 walls, 15% infill.3mf\",\"gcode_file\":\"/data/Metadata/my_model.gcode\",\"mc_percent\":5,\"mc_remaining_time\":30,\"nozzle_temper\":220,\"bed_temper\":60,\"ams_mapping\":[3],\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"3\",\"remain\":80}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Equal(13.26f, job.EstimatedGrams);
        Assert.Equal(PrintJobStatus.Running, job.Status);
        Assert.Equal("my_model.gcode", job.PrintFileName);
        await _ftpService.Received().DownloadPrintFileAsync("192.168.1.50", "12345678", "my_model.gcode");
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_PersistsMappingOnExistingJobFromDb()
    {
        var printerId = Guid.NewGuid();
        var tray4Spool = BuildSpool(weight: 1000);
        var job = BuildRunningJob(printerId, tray4Spool.Id);
        job.PrintFileName = "my_model.gcode";
        job.AmsMapping = "3";
        job.GcodeFileName = "my_model.gcode";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = "192.168.1.50",
            AccessCode = "12345678",
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray4SpoolId = tray4Spool.Id
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        // Memory cache empty (simulates restart) — must use job.AmsMapping from DB.
        _statusService.GetAmsMapping(printerId).Returns(Array.Empty<int>());
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());
        _ftpService.DownloadPrintFileAsync("192.168.1.50", "12345678", "my_model.gcode")
            .Returns(new byte[] { 1 });
        _gcodeParser.ParseSliceInfoFilamentUsage(Arg.Any<byte[]>(), Arg.Is<IReadOnlyList<int>>(m =>
            m.Count == 1 && m[0] == 3))
            .Returns(new SliceInfoFilamentUsage(13.26f, new Dictionary<int, float> { [3] = 13.26f }));

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"my_model.gcode\",\"mc_percent\":5,\"mc_remaining_time\":30,\"nozzle_temper\":220,\"bed_temper\":60,\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"3\",\"remain\":80}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Equal(13.26f, job.EstimatedGrams);
        Assert.Equal(3, job.Filaments.First().SlotIndex);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_CorrectsWrongTray4SpoolToTrayNow()
    {
        var printerId = Guid.NewGuid();
        var tray1Spool = BuildSpool(weight: 1000);
        tray1Spool.ColorName = "Black";
        tray1Spool.ColorHex = "#161616";
        var tray4Spool = BuildSpool(weight: 1000);
        tray4Spool.ColorName = "Grey";
        tray4Spool.ColorHex = "#898989";

        // Bug state: job linked to Tray4 Grey while print is actually on Tray1 Black.
        var job = BuildRunningJob(printerId, tray4Spool.Id);
        job.PrintFileName = "part.3mf";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray1SpoolId = tray1Spool.Id,
            Tray4SpoolId = tray4Spool.Id,
            Tray1Occupied = true,
            Tray4Occupied = true,
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray1Spool.Id).Returns(tray1Spool);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsTraysUsed(printerId).Returns(new[] { 0 });

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"part.3mf\",\"mc_percent\":50,\"mc_remaining_time\":40,\"nozzle_temper\":220,\"bed_temper\":60,\"ams\":{\"tray_now\":\"0\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":80},{\"id\":\"3\",\"remain\":90}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Equal(PrintJobStatus.Running, job.Status);
        Assert.Equal(tray1Spool.Id, job.SpoolId);
        Assert.True(job.Tray1Active);
        Assert.False(job.Tray4Active);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0 && f.SpoolId == tray1Spool.Id);
        Assert.DoesNotContain(job.Filaments, f => f.SlotIndex == 3);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_UnknownJobSameTaskId_RevivesAndSetsTrayActive()
    {
        var printerId = Guid.NewGuid();
        var tray4Spool = BuildSpool(weight: 1000);
        tray4Spool.ColorName = "Black";
        var job = BuildRunningJob(printerId, null);
        job.Status = PrintJobStatus.Unknown;
        job.FinishedAt = DateTime.UtcNow.AddMinutes(-5);
        job.TaskId = "1121773575";
        job.PrintFileName = "_Superseded_ v0.3 - 2-Tone 3 Wall";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray1SpoolId = Guid.NewGuid(),
            Tray4SpoolId = tray4Spool.Id,
            Tray1Occupied = true,
            Tray4Occupied = true,
        });
        _printJobRepo.GetByTaskIdAsync("1121773575").Returns(job);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"1121773575\",\"subtask_name\":\"_Superseded_ v0.3 - 2-Tone 3 Wall\",\"mc_percent\":0,\"mc_remaining_time\":101,\"nozzle_temper\":157,\"bed_temper\":63,\"ams\":{\"tray_now\":\"3\",\"tray_exist_bits\":\"9\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"tray_type\":\"PLA\"},{\"id\":\"1\"},{\"id\":\"2\"},{\"id\":\"3\",\"tray_type\":\"PETG\"}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Equal(PrintJobStatus.Running, job.Status);
        Assert.Null(job.FinishedAt);
        Assert.True(job.Tray4Active);
        Assert.Equal(tray4Spool.Id, job.SpoolId);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_AmsMappingMarksBothTraysActive()
    {
        var printerId = Guid.NewGuid();
        var tray1Spool = BuildSpool(weight: 1000);
        tray1Spool.ColorName = "White";
        var tray4Spool = BuildSpool(weight: 1000);
        tray4Spool.ColorName = "Black";
        var job = BuildRunningJob(printerId, tray4Spool.Id);
        job.PrintFileName = "2-Tone.3mf";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray1SpoolId = tray1Spool.Id,
            Tray4SpoolId = tray4Spool.Id,
            Tray1Occupied = true,
            Tray4Occupied = true,
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray1Spool.Id).Returns(tray1Spool);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsMapping(printerId).Returns(new[] { 0, 3 });
        _statusService.GetAmsTraysUsed(printerId).Returns(new[] { 3 });

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"2-Tone.3mf\",\"mc_percent\":1,\"mc_remaining_time\":90,\"nozzle_temper\":220,\"bed_temper\":60,\"ams_mapping\":[0,3],\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":80},{\"id\":\"3\",\"remain\":90}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.True(job.Tray1Active);
        Assert.True(job.Tray4Active);
        Assert.Equal(tray4Spool.Id, job.SpoolId); // tray_now = T4
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 3);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_KeepsPlannedTraysWhenTrayNowClears()
    {
        // Regression: between color swaps Bambu sends tray_now=255. Sync used to clear
        // Tray1/3/4 Active even though the cloud plan was already applied.
        var printerId = Guid.NewGuid();
        var white = BuildSpool(weight: 1000);
        white.ColorName = "White";
        var red = BuildSpool(weight: 1000);
        red.ColorName = "Red";
        var black = BuildSpool(weight: 1000);
        black.ColorName = "Black";
        var job = BuildRunningJob(printerId, red.Id);
        job.PrintFileName = "2-Tone.3mf";
        job.EstimatedGrams = 0.85f;
        job.AmsMapping = "0,2,3";
        job.Tray1Active = true;
        job.Tray1Weight = 0.33f;
        job.Tray3Active = true;
        job.Tray3Weight = 0.38f;
        job.Tray4Active = true;
        job.Tray4Weight = 0.14f;
        job.Filaments =
        [
            new PrintJobFilament { Id = Guid.NewGuid(), PrintJobId = job.Id, SpoolId = white.Id, SlotIndex = 0, GramsUsed = 0.33f, ColorName = "White", ColorHex = "#FFFFFF" },
            new PrintJobFilament { Id = Guid.NewGuid(), PrintJobId = job.Id, SpoolId = red.Id, SlotIndex = 2, GramsUsed = 0.38f, ColorName = "Red", ColorHex = "#C52C18" },
            new PrintJobFilament { Id = Guid.NewGuid(), PrintJobId = job.Id, SpoolId = black.Id, SlotIndex = 3, GramsUsed = 0.14f, ColorName = "Black", ColorHex = "#000000" },
        ];

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray1SpoolId = white.Id,
            Tray3SpoolId = red.Id,
            Tray4SpoolId = black.Id,
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(white.Id).Returns(white);
        _spoolRepo.GetByIdAsync(red.Id).Returns(red);
        _spoolRepo.GetByIdAsync(black.Id).Returns(black);
        _statusService.GetAmsMapping(printerId).Returns(Array.Empty<int>());
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"2-Tone.3mf\",\"mc_percent\":40,\"mc_remaining_time\":50,\"nozzle_temper\":220,\"bed_temper\":60,\"ams\":{\"tray_now\":\"255\",\"ams\":[{\"id\":\"0\",\"tray\":[]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.True(job.Tray1Active);
        Assert.True(job.Tray3Active);
        Assert.True(job.Tray4Active);
        Assert.Equal(0.33f, job.Tray1Weight);
        Assert.Equal(0.38f, job.Tray3Weight);
        Assert.Equal(0.14f, job.Tray4Weight);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_CloudAmsDetailMapping_WritesTrayActiveAndWeightsToDb()
    {
        // HA-style: cloud weight + amsDetailMapping → PrintJobs Tray*Active / Tray*Weight.
        var printerId = Guid.NewGuid();
        var white = BuildSpool(weight: 1000);
        white.ColorName = "White";
        white.ColorHex = "#FFFFFF";
        var red = BuildSpool(weight: 1000);
        red.ColorName = "Red";
        red.ColorHex = "#C52C18";
        var black = BuildSpool(weight: 1000);
        black.ColorName = "Black";
        black.ColorHex = "#000000";

        var job = BuildRunningJob(printerId, null);
        job.PrintFileName = "0.2mm 层高, 2 层墙, 10% 填充-.3mf";
        job.TaskId = "1122821687";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Name = "Hub one",
            Protocol = "mqtt_cloud",
            SerialNumber = "03900D631517328",
            CloudToken = "enc-token",
            HasAms = true,
            Tray1SpoolId = white.Id,
            Tray3SpoolId = red.Id,
            Tray4SpoolId = black.Id,
            Tray1Occupied = true,
            Tray3Occupied = true,
            Tray4Occupied = true,
            IpAddress = "us.mqtt.bambulab.com",
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("1122821687").Returns(job);
        _spoolRepo.GetByIdAsync(white.Id).Returns(white);
        _spoolRepo.GetByIdAsync(red.Id).Returns(red);
        _spoolRepo.GetByIdAsync(black.Id).Returns(black);
        _statusService.GetAmsMapping(printerId).Returns(Array.Empty<int>());
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        _cloudTaskService.GetActiveTaskUsageAsync(
                "03900D631517328", "enc-token", "1122821687", Arg.Any<string?>())
            .Returns(new BambuTaskFilamentUsage(0.85f, new Dictionary<int, float>
            {
                [0] = 0.33f,
                [2] = 0.38f,
                [3] = 0.14f,
            }));

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"1122821687\",\"subtask_name\":\"0.2mm \\u5c42\\u9ad8, 2 \\u5c42\\u5899, 10% \\u586b\\u5145-.3mf\",\"mc_percent\":5,\"mc_remaining_time\":15,\"nozzle_temper\":220,\"bed_temper\":60,\"ams\":{\"tray_now\":\"0\",\"ams\":[{\"id\":\"0\",\"tray\":[]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Equal(0.85f, job.EstimatedGrams);
        Assert.Equal("0,2,3", job.AmsMapping);
        Assert.True(job.Tray1Active);
        Assert.True(job.Tray3Active);
        Assert.True(job.Tray4Active);
        Assert.False(job.Tray2Active);
        Assert.Equal(0.33f, job.Tray1Weight);
        Assert.Equal(0.38f, job.Tray3Weight);
        Assert.Equal(0.14f, job.Tray4Weight);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0 && f.SpoolId == white.Id);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 2 && f.SpoolId == red.Id);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 3 && f.SpoolId == black.Id);
        await _cloudTaskService.Received().GetActiveTaskUsageAsync(
            "03900D631517328", "enc-token", "1122821687", Arg.Any<string?>());
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_FirstAmsMqtt_StoresTrayActiveInDb()
    {
        var printerId = Guid.NewGuid();
        var tray1 = BuildSpool(weight: 1000);
        tray1.ColorName = "White";
        tray1.Material = "PLA";
        var tray4 = BuildSpool(weight: 1000);
        tray4.ColorName = "Black";
        tray4.Material = "PETG";

        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.GetByTaskIdAsync(Arg.Any<string>()).Returns((PrintJob?)null);
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray1SpoolId = tray1.Id,
            Tray4SpoolId = tray4.Id,
            Tray1Occupied = true,
            Tray4Occupied = true,
        });
        _spoolRepo.GetByIdAsync(tray1.Id).Returns(tray1);
        _spoolRepo.GetByIdAsync(tray4.Id).Returns(tray4);
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        PrintJob? saved = null;
        _printJobRepo.UpdateAsync(Arg.Any<PrintJob>()).Returns(x =>
        {
            saved = x.Arg<PrintJob>();
            return saved;
        });

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"1121773575\",\"subtask_name\":\"_Superseded_ v0.3 - 2-Tone 3 Wall\",\"mc_percent\":0,\"mc_remaining_time\":101,\"nozzle_temper\":157,\"bed_temper\":63,\"ams\":{\"tray_now\":\"3\",\"tray_exist_bits\":\"9\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"tray_type\":\"PLA\",\"tray_color\":\"FFFFFFFF\"},{\"id\":\"1\"},{\"id\":\"2\"},{\"id\":\"3\",\"tray_type\":\"PETG\",\"tray_color\":\"000000FF\"}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        await _printJobRepo.Received().CreateAsync(Arg.Any<PrintJob>());
        Assert.NotNull(saved);
        Assert.True(saved!.Tray4Active, "tray_now=3 must set Tray4Active on first AMS MQTT");
        Assert.False(saved.Tray1Active, "loaded PLA on T1 must not be Active until ams_mapping / cloud plan says so");
        Assert.False(saved.Tray2Active);
        Assert.False(saved.Tray3Active);
        Assert.Equal(tray4.Id, saved.SpoolId);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_FailedJobSameTaskId_StaysFrozen_OpensNewJob()
    {
        var printerId = Guid.NewGuid();
        var tray4 = BuildSpool(weight: 1000);
        var failed = BuildRunningJob(printerId, null);
        failed.Status = PrintJobStatus.Failed;
        failed.FinishedAt = DateTime.UtcNow.AddSeconds(-30);
        failed.TaskId = "1121813625";
        failed.PrintFileName = "_Superseded_ v0.3 - 2-Tone 3 Wall";
        var failedId = failed.Id;

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray4SpoolId = tray4.Id,
            Tray4Occupied = true,
        });
        // Prev IDLE → new print session (not a duplicate RUNNING echo).
        _statusService.GetStatus(printerId).Returns(
            new PrinterStatus("IDLE", 0, 0, null, 0, 0, 0f, 0f, DateTime.UtcNow));
        _printJobRepo.GetByTaskIdAsync("1121813625").Returns(failed);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _spoolRepo.GetByIdAsync(tray4.Id).Returns(tray4);
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        PrintJob? created = null;
        _printJobRepo.CreateAsync(Arg.Any<PrintJob>()).Returns(x =>
        {
            created = x.Arg<PrintJob>();
            return created;
        });
        _printJobRepo.UpdateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"1121813625\",\"subtask_name\":\"_Superseded_ v0.3 - 2-Tone 3 Wall\",\"mc_percent\":0,\"mc_remaining_time\":90,\"nozzle_temper\":160,\"bed_temper\":60,\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"3\",\"tray_type\":\"PETG\"}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        // Failed id stays frozen
        Assert.Equal(PrintJobStatus.Failed, failed.Status);
        Assert.Equal(failedId, failed.Id);
        Assert.NotNull(failed.FinishedAt);

        // New print gets a new job id
        Assert.NotNull(created);
        Assert.NotEqual(failedId, created!.Id);
        Assert.Equal(PrintJobStatus.Running, created.Status);
    }

    [Fact]
    public void PrintTitlesMatch_TreatsCloudAndMqttSupersededAsSame()
    {
        Assert.True(MqttMessageProcessor.PrintTitlesMatch(
            "[Superseded] v0.3 - 2-Tone 3 Wall",
            "_Superseded_ v0.3 - 2-Tone 3 Wall"));
        Assert.False(MqttMessageProcessor.PrintTitlesMatch(
            "[Superseded] v0.3 - 2-Tone 3 Wall",
            "_Superseded_ v0.2 - 2-Tone 3 Wall"));
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_SupersededTitleVariant_DoesNotCreateDuplicate()
    {
        var printerId = Guid.NewGuid();
        var tray4Spool = BuildSpool(weight: 1000);
        // Active job already open under cloud-style title, no taskId yet.
        var job = BuildRunningJob(printerId, tray4Spool.Id);
        job.PrintFileName = "[Superseded] v0.3 - 2-Tone 3 Wall";
        job.TaskId = null;

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray4SpoolId = tray4Spool.Id,
            Tray4Occupied = true,
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("1121773575").Returns((PrintJob?)null);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"1121773575\",\"subtask_name\":\"_Superseded_ v0.3 - 2-Tone 3 Wall\",\"mc_percent\":0,\"mc_remaining_time\":100,\"nozzle_temper\":160,\"bed_temper\":60,\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"3\",\"tray_type\":\"PETG\"}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        await _printJobRepo.DidNotReceive().CreateAsync(Arg.Any<PrintJob>());
        Assert.Equal(PrintJobStatus.Running, job.Status);
        Assert.Equal("_Superseded_ v0.3 - 2-Tone 3 Wall", job.PrintFileName);
        Assert.Equal("1121773575", job.TaskId);
        Assert.True(job.Tray4Active);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_UnknownSupersededTitle_ReusedInsteadOfDuplicate()
    {
        var printerId = Guid.NewGuid();
        var tray4Spool = BuildSpool(weight: 1000);
        var unknown = BuildRunningJob(printerId, null);
        unknown.Status = PrintJobStatus.Unknown;
        unknown.FinishedAt = DateTime.UtcNow.AddMinutes(-1);
        unknown.PrintFileName = "[Superseded] v0.3 - 2-Tone 3 Wall";
        unknown.TaskId = null;

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            HasAms = true,
            Tray4SpoolId = tray4Spool.Id,
            Tray4Occupied = true,
        });
        _printJobRepo.GetByTaskIdAsync("1121773575").Returns((PrintJob?)null);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns((PrintJob?)null);
        _printJobRepo.GetByPrinterIdAsync(printerId).Returns(new[] { unknown });
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"1121773575\",\"subtask_name\":\"_Superseded_ v0.3 - 2-Tone 3 Wall\",\"mc_percent\":0,\"mc_remaining_time\":100,\"nozzle_temper\":160,\"bed_temper\":60,\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"3\",\"tray_type\":\"PETG\"}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        await _printJobRepo.DidNotReceive().CreateAsync(Arg.Any<PrintJob>());
        Assert.Equal(PrintJobStatus.Running, unknown.Status);
        Assert.True(unknown.Tray4Active);
        Assert.Equal("1121773575", unknown.TaskId);
    }

    [Fact]
    public async Task ProcessAsync_WhenRunning_StoresEstimatedGramsFromSliceInfo()
    {
        var printerId = Guid.NewGuid();
        var tray4Spool = BuildSpool(weight: 1000);
        var job = BuildRunningJob(printerId, tray4Spool.Id);

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            IpAddress = "192.168.1.50",
            AccessCode = "12345678",
            Protocol = "mqtt_lan",
            HasAms = true,
            Tray4SpoolId = tray4Spool.Id
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _spoolRepo.GetByIdAsync(tray4Spool.Id).Returns(tray4Spool);
        _statusService.GetAmsMapping(printerId).Returns(new[] { 3 });
        _ftpService.DownloadPrintFileAsync("192.168.1.50", "12345678", Arg.Any<string>())
            .Returns(new byte[] { 1 });
        _gcodeParser.ParseSliceInfoFilamentUsage(Arg.Any<byte[]>(), Arg.Any<IReadOnlyList<int>>())
            .Returns(new SliceInfoFilamentUsage(13.26f, new Dictionary<int, float> { [3] = 13.26f }));

        var payload =
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"subtask_name\":\"test.gcode\",\"mc_percent\":5,\"mc_remaining_time\":30,\"nozzle_temper\":220,\"bed_temper\":60,\"ams_mapping\":[3],\"ams\":{\"tray_now\":\"3\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"3\",\"remain\":80}]}]}}}";

        await _sut.ProcessAsync(payload, printerId);

        Assert.Equal(13.26f, job.EstimatedGrams);
        Assert.Equal(0f, job.GramsUsed);
        Assert.False(job.FilamentDeducted);
        Assert.Single(job.Filaments);
        Assert.Equal(13.26f, job.Filaments.First().GramsUsed);
        Assert.Equal(3, job.Filaments.First().SlotIndex);
        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_FtpFails_NoAmsData_SkipsDeduction()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        _printerRepo.GetByIdAsync(printerId).Returns(BuildPrinterWithFtp());
        _ftpService.DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns((byte[]?)null);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));
        _statusService.GetAmsSnapshot(printerId).Returns((AmsSnapshot?)null);

        await _sut.ProcessAsync(FinishPayload(), printerId);

        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_NoPrinterIp_SkipsDeduction()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer { Id = printerId, IpAddress = string.Empty });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(FinishPayload(), printerId);

        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_CloudPrinter_UsesTaskApi()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 500);
        var cloudPrinter = new Printer
        {
            Id = printerId,
            Name = "My Printer",
            Protocol = "mqtt_cloud",
            SerialNumber = "ABCDEF123456",
            CloudToken = "encrypted-token",
            IpAddress = "us.mqtt.bambulab.com"
        };
        _printerRepo.GetByIdAsync(printerId).Returns(cloudPrinter);
        _cloudTaskService.GetLastTaskGramsAsync("ABCDEF123456", "encrypted-token", Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(18.5f);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, spool.Id));
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        await _sut.ProcessAsync(FinishPayload(), printerId);

        Assert.Equal(500f - 18.5f, spool.CurrentWeightG);
        await _ftpService.DidNotReceive().DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_CloudPrinter_EmptyFileName_StillDeductsFromSpool()
    {
        // Regression: no-AMS cloud printers send subtask_name="" so grams must not short-circuit on empty name
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var spool = BuildSpool(weight: 300);
        var cloudPrinter = new Printer
        {
            Id = printerId,
            Name = "Cloud Printer",
            Protocol = "mqtt_cloud",
            SerialNumber = "XYZ987",
            CloudToken = "enc-token",
            IpAddress = "us.mqtt.bambulab.com"
        };
        _printerRepo.GetByIdAsync(printerId).Returns(cloudPrinter);
        _cloudTaskService.GetLastTaskGramsAsync("XYZ987", "enc-token", "task-001", Arg.Any<string?>())
            .Returns(12.3f);
        var runningJob = BuildRunningJob(printerId, spool.Id);
        runningJob.TaskId = "task-001";
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(runningJob);
        _spoolRepo.GetByIdAsync(spool.Id).Returns(spool);
        _spoolRepo.UpdateAsync(Arg.Any<Spool>()).Returns(x => x.Arg<Spool>());

        // FINISH payload with empty subtask_name — no-AMS cloud printer scenario
        await _sut.ProcessAsync(FinishPayloadEmptyName(), printerId);

        Assert.Equal(300f - 12.3f, spool.CurrentWeightG, precision: 2);
        await _ftpService.DidNotReceive().DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_AlwaysLogsActivityCard()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        // FTP fails — no grams — but card should still appear
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer { Id = printerId, IpAddress = string.Empty });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(FinishPayload(), printerId);

        await _activity.Received(1).LogAsync(
            "PrintCompleted", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
    }

    // ── FAILED / CANCELLED lifecycle tests ──────────────────────────────────

    [Fact]
    public async Task ProcessAsync_WhenFailed_ClosesJobAsFailed_ClearsPredictedGrams_NoDeduction()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var white = BuildSpool(weight: 1000);
        white.ColorName = "White";
        white.ColorHex = "#FFFFFF";
        var job = BuildRunningJob(printerId, white.Id);
        job.EstimatedGrams = 12.5f;
        job.Tray1Active = true;
        job.Tray1Weight = 12.5f;
        job.Filaments.Add(new PrintJobFilament
        {
            Id = Guid.NewGuid(),
            PrintJobId = job.Id,
            SpoolId = white.Id,
            ColorName = "White",
            ColorHex = "#FFFFFF",
            GramsUsed = 12.5f,
            SlotIndex = 0,
        });
        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            HasAms = true,
            Tray1SpoolId = white.Id,
        });
        _spoolRepo.GetByIdAsync(white.Id).Returns(white);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.UpdateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        await _sut.ProcessAsync(FailedPayload(), printerId);

        await _printJobRepo.Received().UpdateAsync(Arg.Is<PrintJob>(j =>
            j.Status == PrintJobStatus.Failed
            && j.FinishedAt != null
            && j.GramsUsed == 0
            && j.Tray1Weight == 12.5f
            && j.Tray1Active
            && j.Filaments.Any(f => f.SlotIndex == 0 && f.GramsUsed == 12.5f && f.ColorHex == "#FFFFFF")
            && !j.FilamentDeducted
            && j.EstimatedFinishTime == null));
        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFailed_CloudTrays_SetsActiveFlagsForHistoryIcons()
    {
        // Short fail before mid-print estimate landed — cloud still has amsDetailMapping.
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        var white = BuildSpool(weight: 1000);
        white.ColorHex = "#FFFFFF";
        var red = BuildSpool(weight: 1000);
        red.ColorHex = "#C52C18";
        var black = BuildSpool(weight: 1000);
        black.ColorHex = "#000000";

        var job = BuildRunningJob(printerId, null);
        job.TaskId = "fail-cloud-trays";
        job.PrintFileName = "0.2mm layer, 2 walls.3mf";

        _printerRepo.GetByIdAsync(printerId).Returns(new Printer
        {
            Id = printerId,
            Protocol = "mqtt_cloud",
            SerialNumber = "A1SERIAL",
            CloudToken = "enc",
            HasAms = true,
            Tray1SpoolId = white.Id,
            Tray3SpoolId = red.Id,
            Tray4SpoolId = black.Id,
        });
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("fail-cloud-trays").Returns(job);
        _spoolRepo.GetByIdAsync(white.Id).Returns(white);
        _spoolRepo.GetByIdAsync(red.Id).Returns(red);
        _spoolRepo.GetByIdAsync(black.Id).Returns(black);
        _statusService.GetAmsTraysUsed(printerId).Returns(Array.Empty<int>());
        _cloudTaskService.GetLastTaskUsageAsync("A1SERIAL", "enc", "fail-cloud-trays", Arg.Any<string?>())
            .Returns(new BambuTaskFilamentUsage(0.85f, new Dictionary<int, float>
            {
                [0] = 0.33f,
                [2] = 0.38f,
                [3] = 0.14f,
            }));

        await _sut.ProcessAsync(
            "{\"print\":{\"gcode_state\":\"FAILED\",\"task_id\":\"fail-cloud-trays\",\"subtask_name\":\"0.2mm layer, 2 walls.3mf\",\"mc_percent\":1,\"mc_remaining_time\":0,\"nozzle_temper\":25,\"bed_temper\":25}}",
            printerId);

        Assert.Equal(PrintJobStatus.Failed, job.Status);
        Assert.True(job.Tray1Active);
        Assert.True(job.Tray3Active);
        Assert.True(job.Tray4Active);
        Assert.Equal(0.33f, job.Tray1Weight);
        Assert.Equal(0.38f, job.Tray3Weight);
        Assert.Equal(0.14f, job.Tray4Weight);
        Assert.Equal(0f, job.GramsUsed);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 0 && f.SpoolId == white.Id && Math.Abs(f.GramsUsed - 0.33f) < 0.001f);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 2 && f.SpoolId == red.Id && Math.Abs(f.GramsUsed - 0.38f) < 0.001f);
        Assert.Contains(job.Filaments, f => f.SlotIndex == 3 && f.SpoolId == black.Id && Math.Abs(f.GramsUsed - 0.14f) < 0.001f);
        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenCancelled_ClosesJobAsCancelled_NoDeduction()
    {
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(CancelledPayload(), printerId);

        await _printJobRepo.Received(1).UpdateAsync(Arg.Is<PrintJob>(j =>
            j.Status == PrintJobStatus.Cancelled && j.FinishedAt != null));
        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenIdleAfterRunning_ClosesJobAsCancelled()
    {
        // Bambu cancel typically goes RUNNING → IDLE (CANCELLED is rare / not in HA state list).
        var printerId = Guid.NewGuid();
        SetupRunningPrev(printerId);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(IdlePayload(), printerId);

        await _printJobRepo.Received(1).UpdateAsync(Arg.Is<PrintJob>(j =>
            j.Status == PrintJobStatus.Cancelled && j.FinishedAt != null));
        await _spoolRepo.DidNotReceive().UpdateAsync(Arg.Any<Spool>());
    }

    [Fact]
    public async Task ProcessAsync_WhenIdleAfterRestart_ClosesOrphanRunningJob()
    {
        // After API restart prev status is null; printer already IDLE but job still Running.
        var printerId = Guid.NewGuid();
        _statusService.GetStatus(printerId).Returns((PrinterStatus?)null);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(IdlePayload(), printerId);

        await _printJobRepo.Received(1).UpdateAsync(Arg.Is<PrintJob>(j =>
            j.Status == PrintJobStatus.Cancelled && j.FinishedAt != null));
    }

    [Fact]
    public async Task ProcessAsync_WhenIdleWhileAlreadyIdle_DoesNotCloseJob()
    {
        var printerId = Guid.NewGuid();
        _statusService.GetStatus(printerId).Returns(
            new PrinterStatus("IDLE", 0, 0, null, 0, 0, 0f, 0f, DateTime.UtcNow));
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(BuildRunningJob(printerId, Guid.NewGuid()));

        await _sut.ProcessAsync(IdlePayload(), printerId);

        await _printJobRepo.DidNotReceive().UpdateAsync(Arg.Any<PrintJob>());
    }

    [Fact]
    public async Task ProcessAsync_WhenFailed_NoOpenJob_DoesNothing()
    {
        _statusService.GetStatus(Arg.Any<Guid>()).Returns(new PrinterStatus("RUNNING", 0, 0, null, 0, 0, 0f, 0f, DateTime.UtcNow));
        _printJobRepo.GetActiveByPrinterIdAsync(Arg.Any<Guid>()).Returns((PrintJob?)null);

        await _sut.ProcessAsync(FailedPayload(), Guid.NewGuid());

        await _printJobRepo.DidNotReceive().UpdateAsync(Arg.Any<PrintJob>());
        await _printJobRepo.DidNotReceive().CreateAsync(Arg.Any<PrintJob>());
    }

    [Fact]
    public async Task ProcessAsync_WhenPauseThenRunning_ReusesSameJobId()
    {
        var printerId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var job = BuildRunningJob(printerId, Guid.NewGuid());
        job.Id = jobId;
        job.TaskId = "task-pause-1";

        _statusService.GetStatus(printerId).Returns(
            new PrinterStatus("RUNNING", 0, 0, "test.gcode", 0, 0, 0f, 0f, DateTime.UtcNow));
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("task-pause-1").Returns(job);
        _printJobRepo.UpdateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        await _sut.ProcessAsync(
            "{\"print\":{\"gcode_state\":\"PAUSE\",\"task_id\":\"task-pause-1\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":220,\"bed_temper\":65}}",
            printerId);

        Assert.Equal(PrintJobStatus.Paused, job.Status);
        Assert.Equal(jobId, job.Id);

        // Resume — same taskId, must not CreateAsync
        _statusService.GetStatus(printerId).Returns(
            new PrinterStatus("PAUSE", 0, 0, "test.gcode", 0, 0, 0f, 0f, DateTime.UtcNow));
        job.Status = PrintJobStatus.Paused;

        await _sut.ProcessAsync(
            "{\"print\":{\"gcode_state\":\"RUNNING\",\"task_id\":\"task-pause-1\",\"subtask_name\":\"test.gcode\",\"mc_percent\":10,\"mc_remaining_time\":50,\"nozzle_temper\":220,\"bed_temper\":65}}",
            printerId);

        Assert.Equal(PrintJobStatus.Running, job.Status);
        Assert.Equal(jobId, job.Id);
        await _printJobRepo.DidNotReceive().CreateAsync(Arg.Any<PrintJob>());
    }

    [Fact]
    public async Task ProcessAsync_WhenIdleAfterPause_DoesNotCancelJob()
    {
        // Pause→IDLE must not close the job — resume keeps the same id.
        var printerId = Guid.NewGuid();
        var job = BuildRunningJob(printerId, Guid.NewGuid());
        job.Status = PrintJobStatus.Paused;
        job.TaskId = "task-pause-2";

        _statusService.GetStatus(printerId).Returns(
            new PrinterStatus("PAUSE", 0, 0, "test.gcode", 0, 0, 0f, 0f, DateTime.UtcNow));
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("task-pause-2").Returns(job);

        await _sut.ProcessAsync(IdlePayload(), printerId);

        await _printJobRepo.DidNotReceive().UpdateAsync(Arg.Is<PrintJob>(j =>
            j.Status == PrintJobStatus.Cancelled));
        Assert.Equal(PrintJobStatus.Paused, job.Status);
    }

    [Fact]
    public async Task ProcessAsync_WhenFinish_UpdatesSameJobId_NoCreate()
    {
        var printerId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var job = BuildRunningJob(printerId, Guid.NewGuid());
        job.Id = jobId;
        job.TaskId = "task-finish-1";
        SetupRunningPrev(printerId);
        _printJobRepo.GetActiveByPrinterIdAsync(printerId).Returns(job);
        _printJobRepo.GetByTaskIdAsync("task-finish-1").Returns(job);
        _printJobRepo.UpdateAsync(Arg.Any<PrintJob>()).Returns(x => x.Arg<PrintJob>());

        await _sut.ProcessAsync(
            "{\"print\":{\"gcode_state\":\"FINISH\",\"task_id\":\"task-finish-1\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":25,\"bed_temper\":25}}",
            printerId);

        await _printJobRepo.Received().UpdateAsync(Arg.Is<PrintJob>(j =>
            j.Id == jobId && j.Status == PrintJobStatus.Finished));
        await _printJobRepo.DidNotReceive().CreateAsync(Arg.Any<PrintJob>());
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private void SetupRunningPrev(Guid printerId) =>
        _statusService.GetStatus(printerId).Returns(
            new PrinterStatus("RUNNING", 0, 0, "test.gcode", 0, 0, 0f, 0f, DateTime.UtcNow));

    private void SetupFtpChain(Guid printerId, float filamentMm)
    {
        var bytes = new byte[] { 1 };
        _printerRepo.GetByIdAsync(printerId).Returns(BuildPrinterWithFtp());
        _ftpService.DownloadPrintFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(bytes);
        _gcodeParser.ParseFilamentUsedMm(bytes, Arg.Any<string>()).Returns(filamentMm);
    }

    private static Printer BuildPrinterWithFtp() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Test Printer",
        IpAddress = "192.168.1.100",
        AccessCode = "12345678",
        Protocol = "mqtt_lan"
    };

    private static string RunningPayload() =>
        "{\"print\":{\"gcode_state\":\"RUNNING\",\"mc_percent\":42,\"mc_remaining_time\":60,\"nozzle_temper\":220,\"bed_temper\":65,\"ams\":{\"tray_now\":\"0\",\"tray_exist_bits\":\"1\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":80,\"tag_uid\":\"0000000000000000\"},{\"id\":\"1\",\"remain\":-1},{\"id\":\"2\",\"remain\":-1},{\"id\":\"3\",\"remain\":-1}]}]}}}";

    private static string FinishPayload() =>
        "{\"print\":{\"gcode_state\":\"FINISH\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":25,\"bed_temper\":25,\"ams\":{\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":65},{\"id\":\"1\",\"remain\":-1},{\"id\":\"2\",\"remain\":-1},{\"id\":\"3\",\"remain\":-1}]}]}}}";

    private static string FinishPayloadTrays1_3_4() =>
        "{\"print\":{\"gcode_state\":\"FINISH\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":25,\"bed_temper\":25,\"ams\":{\"tray_exist_bits\":\"D\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":80,\"tray_color\":\"161616FF\"},{\"id\":\"1\",\"remain\":-1},{\"id\":\"2\",\"remain\":70,\"tray_color\":\"FF0000FF\"},{\"id\":\"3\",\"remain\":90,\"tray_color\":\"FFFFFFFF\"}]}]}}}";

    private static string FinishPayloadTray3Used() =>
        "{\"print\":{\"gcode_state\":\"FINISH\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":25,\"bed_temper\":25,\"ams\":{\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":-1},{\"id\":\"1\",\"remain\":-1},{\"id\":\"2\",\"remain\":65},{\"id\":\"3\",\"remain\":-1}]}]}}}";

    private static string FinishPayloadTray1AndTray3Used() =>
        "{\"print\":{\"gcode_state\":\"FINISH\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":25,\"bed_temper\":25,\"ams\":{\"tray_now\":\"2\",\"ams\":[{\"id\":\"0\",\"tray\":[{\"id\":\"0\",\"remain\":99},{\"id\":\"1\",\"remain\":-1},{\"id\":\"2\",\"remain\":85},{\"id\":\"3\",\"remain\":-1}]}]}}}";


    private static string FinishPayloadNoAms() =>
        "{\"print\":{\"gcode_state\":\"FINISH\",\"subtask_name\":\"test.gcode\",\"nozzle_temper\":25,\"bed_temper\":25}}";

    private static string FinishPayloadEmptyName() =>
        "{\"print\":{\"gcode_state\":\"FINISH\",\"subtask_name\":\"\",\"gcode_file\":\"\",\"task_id\":\"task-001\",\"nozzle_temper\":25,\"bed_temper\":25}}";

    private static string FailedPayload() =>
        "{\"print\":{\"gcode_state\":\"FAILED\",\"nozzle_temper\":25,\"bed_temper\":25}}";

    private static string CancelledPayload() =>
        "{\"print\":{\"gcode_state\":\"CANCELLED\",\"nozzle_temper\":25,\"bed_temper\":25}}";

    private static string IdlePayload() =>
        "{\"print\":{\"gcode_state\":\"IDLE\",\"nozzle_temper\":25,\"bed_temper\":25}}";

    private static Spool BuildSpool(float weight = 500) => new()
    {
        Id = Guid.NewGuid(),
        Brand = "Test",
        Material = "PLA",
        ColorName = "White",
        ColorHex = "#FFFFFF",
        InitialWeightG = weight,
        CurrentWeightG = weight,
        SpoolWeightG = 200,
        LowStockThresholdG = 100,
        CreatedAt = DateTime.UtcNow
    };

    private static PrintJob BuildRunningJob(Guid printerId, Guid? spoolId) => new()
    {
        Id = Guid.NewGuid(),
        PrinterId = printerId,
        SpoolId = spoolId,
        PrintFileName = "test.gcode",
        Status = PrintJobStatus.Running,
        Source = "mqtt",
        StartedAt = DateTime.UtcNow.AddMinutes(-10),
        LastUpdatedAt = DateTime.UtcNow.AddMinutes(-10)
    };

    private static Printer BuildPrinter(Guid id, Guid? extraSpoolId = null, bool hasAms = false,
        Guid? tray1SpoolId = null) => new()
    {
        Id = id,
        Name = "Test Printer",
        IpAddress = "192.168.1.100",
        Protocol = "mqtt_lan",
        HasAms = hasAms,
        ExtraSpoolId = extraSpoolId,
        Tray1SpoolId = tray1SpoolId
    };
}
