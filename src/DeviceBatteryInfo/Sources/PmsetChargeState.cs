using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources;

internal static class PmsetChargeState
{
    // Optimized Battery Charging holds a battery on AC below full without charging it.
    public static BatteryStatus Parse(string state, int percent) =>
        state.Trim().ToLowerInvariant() switch
        {
            "discharging" => BatteryStatus.Discharging,
            "charging" or "finishing charge" => BatteryStatus.Charging,
            "charged" => BatteryStatus.Full,
            "ac attached" => percent >= 100 ? BatteryStatus.Full : BatteryStatus.Unknown,
            _ => BatteryStatus.Unknown,
        };
}
