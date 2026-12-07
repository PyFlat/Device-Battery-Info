using System.Globalization;
using System.Text.RegularExpressions;
using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources.Bluetooth;

internal static partial class IoregAccessoryParser
{
    // Seen on a Magic Keyboard and a Magic Trackpad 2: 0 while discharging, 3 while charging over USB.
    // No other value is known to mean anything.
    private const int DischargingFlags = 0;
    private const int ChargingFlags = 3;

    [GeneratedRegex(@"""DeviceAddress"" = ""(?<address>[^""]+)""")]
    private static partial Regex DeviceAddress();

    [GeneratedRegex(@"""BatteryPercent"" = (?<percent>\d+)")]
    private static partial Regex BatteryPercent();

    [GeneratedRegex(@"""BatteryStatusFlags"" = (?<flags>\d+)")]
    private static partial Regex BatteryStatusFlags();

    // Parses `ioreg -r -k BatteryPercent -d 1`: one "+-o" block per accessory with a battery.
    public static IReadOnlyList<AccessoryReading> Parse(string output) =>
        [
            .. output
                .Split("+-o", StringSplitOptions.RemoveEmptyEntries)
                .Select(block => (Block: block, Address: DeviceAddress().Match(block), Percent: BatteryPercent().Match(block)))
                .Where(m => m.Address.Success && m.Percent.Success)
                .Select(m =>
                    new AccessoryReading(
                        NormalizeAddress(m.Address.Groups["address"].Value),
                        $"{m.Percent.Groups["percent"].Value}%",
                        ParseStatus(BatteryStatusFlags().Match(m.Block))
                    )
                ),
        ];

    // ioreg writes "1c-57-dc-87-00-e0", system_profiler "1C:57:DC:87:00:E0".
    public static string NormalizeAddress(string address) =>
        string.Concat(address.Where(char.IsAsciiHexDigit)).ToUpperInvariant();

    private static BatteryStatus ParseStatus(Match flags) =>
        flags.Success && int.TryParse(flags.Groups["flags"].Value, CultureInfo.InvariantCulture, out var value)
            ? value switch
            {
                DischargingFlags => BatteryStatus.Discharging,
                ChargingFlags => BatteryStatus.Charging,
                _ => BatteryStatus.Unknown,
            }
            : BatteryStatus.Unknown;
}
