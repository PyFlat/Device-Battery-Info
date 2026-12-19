using System.Text.RegularExpressions;

namespace DeviceBatteryInfo.Sources.Bluetooth;

internal static partial class IoregAccessoryParser
{
    [GeneratedRegex(@"""DeviceAddress"" = ""(?<address>[^""]+)""")]
    private static partial Regex DeviceAddress();

    [GeneratedRegex(@"""BatteryPercent"" = (?<percent>\d+)")]
    private static partial Regex BatteryPercent();

    // Parses `ioreg -r -k BatteryPercent -d 1`: one "+-o" block per accessory with a battery.
    public static IReadOnlyList<(string Address, string? RawBattery)> Parse(string output) =>
        [
            .. output
                .Split("+-o", StringSplitOptions.RemoveEmptyEntries)
                .Select(block => (Address: DeviceAddress().Match(block), Percent: BatteryPercent().Match(block)))
                .Where(m => m.Address.Success && m.Percent.Success)
                .Select(m => (NormalizeAddress(m.Address.Groups["address"].Value), (string?)$"{m.Percent.Groups["percent"].Value}%")),
        ];

    // ioreg writes "1c-57-dc-87-00-e0", system_profiler "1C:57:DC:87:00:E0".
    public static string NormalizeAddress(string address) =>
        string.Concat(address.Where(char.IsAsciiHexDigit)).ToUpperInvariant();
}
