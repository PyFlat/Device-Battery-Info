using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources.Bluetooth;

// Status stays Unknown where the platform reports no charging state.
internal readonly record struct BluetoothDeviceReading(
    string Name,
    string? RawBattery,
    BatteryStatus Status = BatteryStatus.Unknown
)
{
    public static IReadOnlyList<(string Name, string? RawBattery)> Levels(
        IEnumerable<BluetoothDeviceReading> devices
    ) => [.. devices.Select(d => (d.Name, d.RawBattery))];
}

internal sealed record AccessoryReading(
    string Key,
    string? RawBattery,
    BatteryStatus Status = BatteryStatus.Unknown
);
