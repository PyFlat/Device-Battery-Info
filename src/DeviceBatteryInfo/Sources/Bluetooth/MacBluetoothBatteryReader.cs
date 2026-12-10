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

    public Task<IReadOnlyList<(string Name, string? RawBattery)>> ListDevicesAsync(
        CancellationToken cancellationToken
    ) => FetchAsync(cancellationToken);

    private async Task<IReadOnlyList<(string Name, string? RawBattery)>> FetchAsync(
        CancellationToken cancellationToken
    )
    {
        var accessories = await ReadLevelsAsync(
            _runPmsetAccessories,
            PmsetAccessoryParser.Parse,
            _accessoriesFailed,
            cancellationToken
        );
        var devices = SystemProfilerBluetoothParser
            .ParseConnected(await _runSystemProfiler(cancellationToken))
            .DistinctBy(d => d.Name, StringComparer.Ordinal)
            .Select(d => (d.Name, d.Address, RawBattery: d.RawBattery ?? accessories.GetValueOrDefault(d.Name)))
            .ToList();

        // pmset names an accessory by its HID product string, which some (Apple Magic Keyboard) leave
        // empty, so a device still without a level is matched to the IORegistry by its Bluetooth address.
        if (_runIoregAccessories is not null && devices.Any(d => d.RawBattery is null && d.Address is not null))
        {
            var byAddress = await ReadLevelsAsync(
                _runIoregAccessories,
                IoregAccessoryParser.Parse,
                _ioregFailed,
                cancellationToken
            );
            devices = devices
                .Select(d =>
                    d.RawBattery is null && d.Address is not null
                        ? d with { RawBattery = byAddress.GetValueOrDefault(IoregAccessoryParser.NormalizeAddress(d.Address)) }
                        : d
                )
                .ToList();
        }

        return [.. devices.Select(d => (d.Name, d.RawBattery))];
    }

    private async Task<Dictionary<string, string?>> ReadLevelsAsync(
        Func<CancellationToken, Task<string>> run,
        Func<string, IEnumerable<(string Key, string? RawBattery)>> parse,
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
                .ToDictionary(l => l.Key, l => l.RawBattery, StringComparer.Ordinal);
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
