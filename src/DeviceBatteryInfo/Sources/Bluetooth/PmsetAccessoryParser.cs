using System.Globalization;
using System.Text.RegularExpressions;

namespace DeviceBatteryInfo.Sources.Bluetooth;

internal static partial class PmsetAccessoryParser
{
    // A blank-name line (a keyboard on USB) never matches, so it cannot replace the named one.
    [GeneratedRegex(
        @"^\s*-(?<name>.+?)\s+\(id=\d+\)\s+(?<percent>\d+)%(?:;[ \t]*(?<state>[^;\r\n]*?)[ \t]*(?:;|present:|$))?",
        RegexOptions.Multiline
    )]
    private static partial Regex AccessoryLine();

    public static IReadOnlyList<AccessoryReading> Parse(string output) =>
        [
            .. AccessoryLine()
                .Matches(output)
                .Where(m => !m.Groups["name"].Value.StartsWith("InternalBattery", StringComparison.Ordinal))
                .Select(m =>
                    new AccessoryReading(
                        m.Groups["name"].Value,
                        $"{m.Groups["percent"].Value}%",
                        PmsetChargeState.Parse(
                            m.Groups["state"].Value,
                            int.Parse(m.Groups["percent"].Value, CultureInfo.InvariantCulture)
                        )
                    )
                ),
        ];
}
