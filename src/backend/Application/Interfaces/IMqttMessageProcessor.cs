namespace Application.Interfaces;

public interface IMqttMessageProcessor
{
    Task ProcessAsync(string payload, Guid printerId);

    /// <summary>
    /// HA-style: pull cloud <c>amsDetailMapping</c> onto any running job that still lacks tray grams.
    /// </summary>
    Task RefreshMissingCloudEstimatesAsync(CancellationToken ct = default);
}
