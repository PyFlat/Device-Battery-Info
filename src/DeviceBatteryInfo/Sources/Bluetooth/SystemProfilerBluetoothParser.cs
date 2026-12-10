using System.Text.Json;

namespace DeviceBatteryInfo.Sources.Bluetooth;

internal static class SystemProfilerBluetoothParser
{
    // device_not_connected entries keep a stale cached battery level, so ParseConnected never reads it.
    public static IReadOnlyList<(string Name, string? Address, string? RawBattery)> ParseConnected(string json) =>
        Parse(json, "device_connected", (name, device) => (name, Read(device, "device_address"), PickBattery(device)));

    // Names and addresses only: a device on a USB cable is listed here while macOS still has live data for it.
    public static IReadOnlyList<(string Name, string? Address)> ParseNotConnected(string json) =>
        Parse(json, "device_not_connected", (name, device) => (name, Read(device, "device_address")));

    private static List<T> Parse<T>(string json, string section, Func<string, JsonElement, T> select)
    {
        using var document = JsonDocument.Parse(json);
        var devices = new List<T>();

        if (!document.RootElement.TryGetProperty("SPBluetoothDataType", out var controllers))
        {
            return devices;
        }

        foreach (var controller in controllers.EnumerateArray())
        {
            if (!controller.TryGetProperty(section, out var entries))
            {
                continue;
            }

            foreach (var entry in entries.EnumerateArray())
            {
                foreach (var device in entry.EnumerateObject())
                {
                    devices.Add(select(device.Name, device.Value));
                }
            }
        }

        return devices;
    }

    private static string? PickBattery(JsonElement device)
    {
        if (Read(device, "device_batteryLevelMain") is { } main && BluetoothBatteryParser.ParsePercent(main) is not null)
        {
            return main;
        }

        var sides = new[] { Read(device, "device_batteryLevelLeft"), Read(device, "device_batteryLevelRight") }
            .Where(raw => BluetoothBatteryParser.ParsePercent(raw) is not null)
            .ToArray();

        return sides.Length == 0
            ? null
            : sides.MinBy(raw => BluetoothBatteryParser.ParsePercent(raw));
    }

    private static string? Read(JsonElement device, string property) =>
        device.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
