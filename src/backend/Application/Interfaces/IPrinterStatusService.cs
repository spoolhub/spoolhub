using Application.DTOs;

namespace Application.Interfaces;

public interface IPrinterStatusService
{
    PrinterStatus? GetStatus(Guid printerId);
    void UpdateStatus(Guid printerId, PrinterStatus status);
    bool TryUpdateIp(Guid printerId, string newIp);
    void SaveAmsSnapshot(Guid printerId, AmsSnapshot snapshot);
    AmsSnapshot? GetAmsSnapshot(Guid printerId);
    void ClearAmsSnapshot(Guid printerId);

    /// <summary>Records AMS tray indexes seen in <c>tray_now</c> during the active print.</summary>
    void TrackAmsTrayUsed(Guid printerId, int trayIndex);
    IReadOnlyCollection<int> GetAmsTraysUsed(Guid printerId);
    void ClearAmsTraysUsed(Guid printerId);

    /// <summary>
    /// Stores MQTT <c>print.ams_mapping</c> (slicer filament index → AMS tray index)
    /// captured at print start — same mapping HA uses for per-tray print weight.
    /// </summary>
    void SaveAmsMapping(Guid printerId, IReadOnlyList<int> mapping);
    IReadOnlyList<int> GetAmsMapping(Guid printerId);
    void ClearAmsMapping(Guid printerId);

    /// <summary>
    /// Signal that a pushall should be sent to this printer on the next opportunity.
    /// </summary>
    void RequestPushAll(Guid printerId);
    HashSet<Guid> DrainPushAllRequests();
}
