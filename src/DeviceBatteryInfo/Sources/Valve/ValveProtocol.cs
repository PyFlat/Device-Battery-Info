using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Hid;
using Serilog;

namespace DeviceBatteryInfo.Sources.Valve;

// Report 0x43 layout from SDL's TritonBatteryStatus_t and Linux hid-steam.
internal sealed class ValveProtocol()
    : HidProtocol(
        "Valve",
        vendorId: 0x28DE,
        reportLength: 1,
        HidReportKind.InputOutput,
        usagePage: 0xFF00
    )
{
    internal const int PuckProductId = 0x1304;
    internal const int CableProductId = 0x1302;

    private const byte BatteryReportId = 0x43;
    private const int BatteryReportLength = 15;
    private const int StateIndex = 1;
    private const int LevelIndex = 2;

    private const byte Discharging = 1;
    private const byte Charging = 2;
    private const byte ValidatingSource = 3;
    private const byte ChargingDone = 4;

    private readonly ILogger? _logger;
    private readonly Dictionary<string, string> _lastReportSummary = new(StringComparer.OrdinalIgnoreCase);

    public ValveProtocol(ILogger logger)
        : this() => _logger = logger.ForContext<ValveProtocol>();

    // The puck's dock interface is the only one without an output report.
    public override IReadOnlyList<HidDeviceInfo> Devices { get; } =
        [new("Steam Controller", PuckProductId, CableProductId) { Kind = BatterySourceKind.Controller }];

    // Seen every ~3.5 s over Bluetooth; the rate over the puck and the cable is not known yet.
    public override TimeSpan? ReadBudget => TimeSpan.FromSeconds(5);

    public override async Task<BatteryReading> ReadAsync(
        HidChannel channel,
        HidDeviceInfo device,
        CancellationToken cancellationToken
    )
    {
        var seen = new SortedDictionary<byte, int>();
        try
        {
            var report = await channel.ExchangeAsync(
                [],
                r =>
                {
                    if (r.Length > 0)
                    {
                        seen[r[0]] = seen.GetValueOrDefault(r[0]) + 1;
                    }

                    return IsBatteryReport(r);
                },
                cancellationToken
            );
            return ParseBattery(report);
        }
        finally
        {
            LogReportSummary(channel, seen);
        }
    }

    internal static bool IsBatteryReport(byte[] report) =>
        report.Length >= BatteryReportLength && report[0] == BatteryReportId;

    internal static BatteryReading ParseBattery(ReadOnlySpan<byte> report)
    {
        var state = report[StateIndex];
        var level = report[LevelIndex];
        if (level > 100)
        {
            throw new InvalidOperationException($"The controller reported battery level {level}.");
        }

        return state switch
        {
            Discharging => BatteryReading.FromPercent(level, BatteryStatus.Discharging),
            Charging => BatteryReading.FromPercent(level, level >= 100 ? BatteryStatus.Full : BatteryStatus.Charging),
            ValidatingSource => BatteryReading.FromPercent(level, BatteryStatus.Charging),
            ChargingDone => BatteryReading.FromPercent(level, BatteryStatus.Full),
            _ => throw new InvalidOperationException($"The controller reported charge state {state}."),
        };
    }

    // Test build only.
    private void LogReportSummary(HidChannel channel, SortedDictionary<byte, int> seen)
    {
        if (_logger is null)
        {
            return;
        }

        var summary = seen.Count == 0 ? "none" : string.Join(", ", seen.Select(s => $"0x{s.Key:X2}x{s.Value}"));
        lock (_lastReportSummary)
        {
            if (_lastReportSummary.TryGetValue(channel.DevicePath, out var last) && last == summary)
            {
                return;
            }

            _lastReportSummary[channel.DevicePath] = summary;
        }

        _logger.Information(
            "Steam Controller {ProductId:X4} on {Path}: reports in one read: {Reports}",
            channel.ProductId,
            channel.DevicePath,
            summary
        );
    }
}
