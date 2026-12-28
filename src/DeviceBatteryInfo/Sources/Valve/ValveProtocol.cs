using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Hid;
using Serilog;

namespace DeviceBatteryInfo.Sources.Valve;

// Report 0x43 layout from SDL's TritonBatteryStatus_t and Linux hid-steam.
internal sealed class ValveProtocol : HidProtocol, IDisposable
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

    private const byte WirelessStatusReportId = 0x79;
    private const byte WirelessDisconnected = 1;
    private const byte WirelessConnected = 2;

    internal static readonly TimeSpan ListenerIdleTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReadSlice = TimeSpan.FromMilliseconds(250);

    private readonly RefreshRequests? _refreshRequests;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PathListener> _listeners = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal ValveProtocol()
        : this(null, null, null) { }

    public ValveProtocol(RefreshRequests refreshRequests, ILogger logger)
        : this(refreshRequests, logger, null) { }

    internal ValveProtocol(RefreshRequests? refreshRequests, ILogger? logger, TimeProvider? time)
        : base("Valve", vendorId: 0x28DE, reportLength: 1, HidReportKind.InputOutput, usagePage: 0xFF00)
    {
        _refreshRequests = refreshRequests;
        _time = time ?? TimeProvider.System;
        _logger = (logger ?? Serilog.Core.Logger.None).ForContext<ValveProtocol>();
    }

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
        var listener = EnsureListener(channel);
        var (reading, disconnected) = await listener
            .WaitForReadingAsync(ReadBudget!.Value, cancellationToken)
            .ConfigureAwait(false);
        return disconnected ? reading with { IsStale = true } : reading;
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

    internal static bool? TryParseWirelessStatus(byte[] report) =>
        report.Length >= 2 && report[0] == WirelessStatusReportId
            ? report[1] switch
            {
                WirelessConnected => true,
                WirelessDisconnected => false,
                _ => null,
            }
            : null;

    public void Dispose()
    {
        PathListener[] active;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            active = [.. _listeners.Values];
            _listeners.Clear();
        }

        foreach (var listener in active)
        {
            listener.Dispose();
        }
    }

    private PathListener EnsureListener(HidChannel channel)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_listeners.TryGetValue(channel.DevicePath, out var existing) && existing.TryTouch())
            {
                return existing;
            }

            var created = new PathListener(this, channel.DevicePath, channel.ProductId, channel.OpenReportStream);
            _listeners[channel.DevicePath] = created;
            created.Start();
            return created;
        }
    }

    private void OnChanged() => _refreshRequests?.Request();

    private void OnEnded(PathListener listener)
    {
        lock (_gate)
        {
            if (_listeners.TryGetValue(listener.DevicePath, out var current) && ReferenceEquals(current, listener))
            {
                _listeners.Remove(listener.DevicePath);
            }
        }
    }

    private sealed class PathListener(
        ValveProtocol owner,
        string devicePath,
        int productId,
        Func<IReportStream> openStream
    ) : IDisposable
    {
        private readonly Lock _state = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _firstReading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<byte> _seenReportIds = [];
        private BatteryReading? _reading;
        private byte[]? _lastBatteryPayload;
        private bool _disconnected;
        private bool _retired;
        private long _lastTouchedTicks = owner._time.GetUtcNow().UtcTicks;

        public string DevicePath { get; } = devicePath;

        public void Start() =>
            Task.Factory.StartNew(RunLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        public bool TryTouch()
        {
            lock (_state)
            {
                if (_retired)
                {
                    return false;
                }

                _lastTouchedTicks = owner._time.GetUtcNow().UtcTicks;
                return true;
            }
        }

        public async Task<(BatteryReading Reading, bool Disconnected)> WaitForReadingAsync(
            TimeSpan budget,
            CancellationToken cancellationToken
        )
        {
            lock (_state)
            {
                if (_reading is { } current)
                {
                    return (current, _disconnected);
                }
            }

            try
            {
                await _firstReading.Task.WaitAsync(budget, owner._time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"No battery report from the Steam Controller within {budget.TotalSeconds:0} s.");
            }

            lock (_state)
            {
                return (_reading!, _disconnected);
            }
        }

        private void RunLoop()
        {
            IReportStream? stream = null;
            try
            {
                stream = openStream();
                owner._logger.Information(
                    "Listening to the Steam Controller {ProductId:X4} on {Path}.",
                    productId,
                    DevicePath
                );

                while (!_cts.IsCancellationRequested && !RetireIfIdle())
                {
                    if (stream.Read(ReadSlice) is { Length: > 0 } report)
                    {
                        Handle(report);
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (!_cts.IsCancellationRequested)
                {
                    owner._logger.Information(
                        exception,
                        "Stopped listening to the Steam Controller {ProductId:X4} on {Path}.",
                        productId,
                        DevicePath
                    );
                }

                _firstReading.TrySetException(exception);
            }
            finally
            {
                lock (_state)
                {
                    _retired = true;
                }

                _firstReading.TrySetException(new InvalidOperationException("The Steam Controller listener stopped."));
                try
                {
                    stream?.Dispose();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException) { }

                owner.OnEnded(this);
                _cts.Dispose();
            }
        }

        private void Handle(byte[] report)
        {
            LogFirstReport(report);

            if (TryParseWirelessStatus(report) is { } connected)
            {
                bool changed;
                lock (_state)
                {
                    changed = _disconnected == connected;
                    _disconnected = !connected;
                }

                if (changed)
                {
                    owner._logger.Information(
                        "Steam Controller {ProductId:X4} on {Path}: wireless {State}.",
                        productId,
                        DevicePath,
                        connected ? "connected" : "disconnected"
                    );
                    owner.OnChanged();
                }

                return;
            }

            if (!IsBatteryReport(report))
            {
                return;
            }

            var payload = report[1..BatteryReportLength];
            lock (_state)
            {
                if (_lastBatteryPayload is { } last && last.AsSpan(0, 2).SequenceEqual(payload.AsSpan(0, 2)))
                {
                    return;
                }

                _lastBatteryPayload = payload;
            }

            owner._logger.Information(
                "Steam Controller {ProductId:X4} on {Path}: battery state {State}, level {Level}, raw {Raw}.",
                productId,
                DevicePath,
                payload[0],
                payload[1],
                Convert.ToHexString(payload)
            );

            BatteryReading reading;
            try
            {
                reading = ParseBattery(report);
            }
            catch (InvalidOperationException)
            {
                return;
            }

            lock (_state)
            {
                _reading = reading;
                _disconnected = false;
            }

            _firstReading.TrySetResult();
            owner.OnChanged();
        }

        // Test build only.
        private void LogFirstReport(byte[] report)
        {
            lock (_state)
            {
                if (!_seenReportIds.Add(report[0]))
                {
                    return;
                }
            }

            owner._logger.Information(
                "Steam Controller {ProductId:X4} on {Path}: first report 0x{ReportId:X2}, {Length} bytes.",
                productId,
                DevicePath,
                report[0],
                report.Length
            );
        }

        private bool RetireIfIdle()
        {
            lock (_state)
            {
                if (_retired || owner._time.GetUtcNow().UtcTicks - _lastTouchedTicks >= ListenerIdleTimeout.Ticks)
                {
                    _retired = true;
                    return true;
                }

                return false;
            }
        }

        public void Dispose()
        {
            lock (_state)
            {
                _retired = true;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
    }
}
