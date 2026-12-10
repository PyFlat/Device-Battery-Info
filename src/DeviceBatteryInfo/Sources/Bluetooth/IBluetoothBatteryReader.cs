using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources.Bluetooth;

internal interface IBluetoothBatteryReader
{
    Task<string?> ReadRawAsync(string friendlyName, CancellationToken cancellationToken);

    // Unknown on platforms that report a level only.
    Task<BatteryStatus> ReadStatusAsync(string friendlyName, CancellationToken cancellationToken) =>
        Task.FromResult(BatteryStatus.Unknown);

    Task<IReadOnlyList<(string Name, string? RawBattery)>> ListDevicesAsync(
        CancellationToken cancellationToken
    );
}
