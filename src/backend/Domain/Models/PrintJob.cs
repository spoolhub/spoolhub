namespace Domain.Models;

public class PrintJob
{
    public Guid Id { get; set; }
    public Guid PrinterId { get; set; }
    public Guid? SpoolId { get; set; }

    /// <summary>
    /// AMS / extra tray usage for this job.
    /// Spool UIDs live on <see cref="Printer"/> — when Active is true, look up <c>Printer.TrayNSpoolId</c>.
    /// Weight is grams for that tray on this job (MQTT / slicer / cloud).
    /// </summary>
    public bool Tray1Active { get; set; }
    public float? Tray1Weight { get; set; }
    public bool Tray2Active { get; set; }
    public float? Tray2Weight { get; set; }
    public bool Tray3Active { get; set; }
    public float? Tray3Weight { get; set; }
    public bool Tray4Active { get; set; }
    public float? Tray4Weight { get; set; }
    public bool ExtraActive { get; set; }
    public float? ExtraWeight { get; set; }

    public string? PrintFileName { get; set; }
    /// <summary>Real FTP/gcode basename from MQTT <c>gcode_file</c> (not the profile label).</summary>
    public string? GcodeFileName { get; set; }
    public string? TaskId { get; set; }
    public PrintJobStatus Status { get; set; }
    public float GramsUsed { get; set; } = 0;
    /// <summary>Slicer/cloud planned filament usage (grams), set when the print starts.</summary>
    public float? EstimatedGrams { get; set; }
    /// <summary>
    /// Persisted MQTT <c>ams_mapping</c> (comma-separated AMS tray indexes, slicer filament order).
    /// Source of truth for mid-print estimates after restart.
    /// </summary>
    public string? AmsMapping { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime LastUpdatedAt { get; set; }
    public string Source { get; set; } = "mqtt";
    public string? Notes { get; set; }
    public bool FilamentDeducted { get; set; } = false;
    public int? EstimatedFinishTime { get; set; }
    public Printer Printer { get; set; } = null!;
    public Spool? Spool { get; set; }
    public ICollection<PrintJobFilament> Filaments { get; set; } = [];
}
