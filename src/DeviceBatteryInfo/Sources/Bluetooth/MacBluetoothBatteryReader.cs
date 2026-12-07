using DeviceBatteryInfo.Core;
using Serilog;

namespace DeviceBatteryInfo.Sources.Bluetooth;

internal sealed class MacBluetoothBatteryReader : IBluetoothBatteryReader, IDisposable
{
    private readonly ILogger _logger;
    private readonly Func<CancellationToken, Task<string>> _runSystemProfiler;
    private readonly Func<CancellationToken, Task<string>> _runPmsetAccessories;
    private readonly Func<CancellationToken, Task<string>>? _runIoregAccessories;
    private readonly BluetoothSnapshot _snapshot;
    private readonly FailureLatch _accessoriesFailed = new();
    private readonly FailureLatch _ioregFailed = new();

    public MacBluetoothBatteryReader(ILogger logger)
        : this(logger, RunSystemProfilerAsync, RunPmsetAccessoriesAsync, runIoregAccessories: RunIoregAccessoriesAsync) { }

    internal MacBluetoothBatteryReader(
        ILogger logger,
        Func<CancellationToken, Task<string>> runSystemProfiler,
        Func<CancellationToken, Task<string>> runPmsetAccessories,
        TimeProvider? timeProvider = null,
        Func<CancellationToken, Task<string>>? runIoregAccessories = null
    )
    {
        _logger = logger;
        _runSystemProfiler = runSystemProfiler;
        _runPmsetAccessories = runPmsetAccessories;
        _runIoregAccessories = runIoregAccessories;
        _snapshot = new BluetoothSnapshot(FetchAsync, timeProvider);
    }

    public Task<string?> ReadRawAsync(string friendlyName, CancellationToken cancellationToken) =>
        _snapshot.ReadRawAsync(friendlyName, cancellationToken);

    public Task<BatteryStatus> ReadStatusAsync(string friendlyName, CancellationToken cancellationToken) =>
        _snapshot.ReadStatusAsync(friendlyName, cancellationToken);

    public async Task<IReadOnlyList<(string Name, string? RawBattery)>> ListDevicesAsync(
        CancellationToken cancellationToken
    ) => BluetoothDeviceReading.Levels(await FetchAsync(cancellationToken));

    private async Task<IReadOnlyList<BluetoothDeviceReading>> FetchAsync(
        CancellationToken cancellationToken
    )
    {
        var accessories = await ReadLevelsAsync(
            _runPmsetAccessories,
            PmsetAccessoryParser.Parse,
            _accessoriesFailed,
            cancellationToken
        );
        var profiler = await _runSystemProfiler(cancellationToken);
        var connected = SystemProfilerBluetoothParser
            .ParseConnected(profiler)
            .DistinctBy(d => d.Name, StringComparer.Ordinal)
            .ToList();
        var names = connected.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var devices = connected
            .Select(d =>
            {
                var accessory = accessories.GetValueOrDefault(d.Name);
                return (
                    d.Name,
                    d.Address,
                    RawBattery: d.RawBattery ?? accessory?.RawBattery,
                    Status: accessory?.Status ?? BatteryStatus.Unknown,
                    Offline: false
                );
            })
            .Concat(
                // A keyboard charging over USB is listed as not connected, but pmset and ioreg still know it.
                // Its cached profiler level is stale, so it only counts when one of them reads it live.
                SystemProfilerBluetoothParser
                    .ParseNotConnected(profiler)
                    .Where(d => !names.Contains(d.Name))
                    .DistinctBy(d => d.Name, StringComparer.Ordinal)
                    .Select(d =>
                    {
                        var accessory = accessories.GetValueOrDefault(d.Name);
                        return (
                            d.Name,
                            d.Address,
                            RawBattery: accessory?.RawBattery,
                            Status: accessory?.Status ?? BatteryStatus.Unknown,
                            Offline: true
                        );
                    })
            )
            .ToList();

        // pmset names an accessory by its HID product string, which some (Apple Magic Keyboard) leave
        // empty, so a device still without a level is matched to the IORegistry by its Bluetooth address.
        // The ioreg entry is tied to the exact device, so its charging state also wins over a pmset line
        // matched by name: macOS renames a trackpad on USB, leaving a stale "AC attached; not charging" line.
        if (_runIoregAccessories is not null && devices.Any(d => d.Address is not null))
        {
            var byAddress = await ReadLevelsAsync(
                _runIoregAccessories,
                IoregAccessoryParser.Parse,
                _ioregFailed,
                cancellationToken
            );
            devices = devices
                .Select(d =>
                    d.Address is not null
                    && byAddress.GetValueOrDefault(IoregAccessoryParser.NormalizeAddress(d.Address)) is { } accessory
                        ? d with
                        {
                            RawBattery = d.RawBattery ?? accessory.RawBattery,
                            Status = accessory.Status != BatteryStatus.Unknown ? accessory.Status : d.Status,
                        }
                        : d
                )
                .ToList();
        }

        return
        [
            .. devices
                .Where(d => !d.Offline || d.RawBattery is not null)
                .Select(d => new BluetoothDeviceReading(d.Name, d.RawBattery, d.Status)),
        ];
    }

    private async Task<Dictionary<string, AccessoryReading>> ReadLevelsAsync(
        Func<CancellationToken, Task<string>> run,
        Func<string, IEnumerable<AccessoryReading>> parse,
        FailureLatch failure,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var levels = parse(await run(cancellationToken));
            failure.Clear();
            return levels
                .DistinctBy(l => l.Key, StringComparer.Ordinal)
                .ToDictionary(l => l.Key, StringComparer.Ordinal);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The picker fetches outside the snapshot gate, so two failures can race to log.
            if (failure.TrySet())
            {
                _logger.Warning(exception, "The Bluetooth accessory battery levels could not be read.");
            }

            return [];
        }
    }

    public void Dispose() => _snapshot.Dispose();

    private static Task<string> RunSystemProfilerAsync(CancellationToken cancellationToken) =>
        ExternalProcess.RunAsync(
            "/usr/sbin/system_profiler",
            "system_profiler",
            ["SPBluetoothDataType", "-json"],
            cancellationToken
        );

    private static Task<string> RunPmsetAccessoriesAsync(CancellationToken cancellationToken) =>
        ExternalProcess.RunAsync(
            "/usr/bin/pmset",
            "pmset",
            ["-g", "accps"],
            cancellationToken
        );

    private static Task<string> RunIoregAccessoriesAsync(CancellationToken cancellationToken) =>
        ExternalProcess.RunAsync(
            "/usr/sbin/ioreg",
            "ioreg",
            ["-r", "-k", "BatteryPercent", "-d", "1"],
            cancellationToken
        );

    private sealed class FailureLatch
    {
        private int _failed;

        public bool TrySet() => Interlocked.Exchange(ref _failed, 1) == 0;

        public void Clear() => Interlocked.Exchange(ref _failed, 0);
    }
}
