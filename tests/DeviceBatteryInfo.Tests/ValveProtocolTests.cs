using System.Collections.Concurrent;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Hid;
using DeviceBatteryInfo.Sources.Valve;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class ValveProtocolTests
{
    private static byte[] BatteryReport(byte state, byte level) =>
        [0x43, state, level, 0x10, 0x0F, 0x20, 0x0E, 0x00, 0x00, 0x2C, 0x01, 0x00, 0x00, 0xF4, 0x01];

    [Test]
    public void Reads_level_and_state_from_the_battery_report()
    {
        var reading = ValveProtocol.ParseBattery(BatteryReport(1, 82));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Percent, Is.EqualTo(82));
            Assert.That(reading.Status, Is.EqualTo(BatteryStatus.Discharging));
        }
    }

    [TestCase(2, 60, BatteryStatus.Charging)]
    [TestCase(2, 100, BatteryStatus.Full)]
    [TestCase(3, 60, BatteryStatus.Charging)]
    [TestCase(4, 100, BatteryStatus.Full)]
    public void Maps_the_charge_state(byte state, byte level, BatteryStatus expected) =>
        Assert.That(ValveProtocol.ParseBattery(BatteryReport(state, level)).Status, Is.EqualTo(expected));

    [Test]
    public void An_unknown_state_or_level_throws()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => ValveProtocol.ParseBattery(BatteryReport(0, 50)), Throws.InvalidOperationException);
            Assert.That(() => ValveProtocol.ParseBattery(BatteryReport(1, 101)), Throws.InvalidOperationException);
        }
    }

    [Test]
    public void Only_a_full_battery_report_counts()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValveProtocol.IsBatteryReport(BatteryReport(1, 50)), Is.True);
            Assert.That(ValveProtocol.IsBatteryReport([0x43, 1, 50]), Is.False);
            Assert.That(ValveProtocol.IsBatteryReport([0x42, .. new byte[45]]), Is.False);
        }
    }

    [Test]
    public void A_usage_page_without_a_usage_matches_any_usage_on_that_page()
    {
        var windows = new HidCandidate("p", 0x28DE, 0x1304, 2, "Puck", 0, UsagePage: 0xFF00, Usage: 0x0002);
        var unix = windows with { UsagePage = null, Usage = null, Usages = [(0x0001, 0x0006), (0xFF00, 0x0001)] };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windows.HasUsage(0xFF00, null), Is.True);
            Assert.That(unix.HasUsage(0xFF00, null), Is.True);
            Assert.That(windows.HasUsage(0xFF01, null), Is.False);
            Assert.That(windows.HasUsage(0xFF00, 0x0001), Is.False);
        }
    }

    [Test]
    public void Reads_the_wireless_status()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ValveProtocol.TryParseWirelessStatus([0x79, 2]), Is.True);
            Assert.That(ValveProtocol.TryParseWirelessStatus([0x79, 1]), Is.False);
            Assert.That(ValveProtocol.TryParseWirelessStatus([0x79, 3]), Is.Null);
            Assert.That(ValveProtocol.TryParseWirelessStatus([0x43, 2]), Is.Null);
        }
    }

    [Test]
    public async Task The_listener_keeps_the_latest_reading_and_wakes_the_poll_loop()
    {
        var stream = new FakeReportStream();
        var refresh = new RefreshRequests();
        var wakes = 0;
        refresh.Requested += (_, _) => Interlocked.Increment(ref wakes);
        using var protocol = new ValveProtocol(refresh, null, null);
        var channel = Channel(stream);

        stream.Push([0x42, .. new byte[45]]);
        stream.Push(BatteryReport(1, 70));
        var first = await protocol.ReadAsync(channel, protocol.Devices[0], CancellationToken.None);

        stream.Push(BatteryReport(2, 71));
        await WaitUntilAsync(() => Volatile.Read(ref wakes) >= 2);
        var charging = await protocol.ReadAsync(channel, protocol.Devices[0], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Percent, Is.EqualTo(70));
            Assert.That(first.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(charging.Percent, Is.EqualTo(71));
            Assert.That(charging.Status, Is.EqualTo(BatteryStatus.Charging));
            Assert.That(stream.WriteCount, Is.Zero);
        }
    }

    [Test]
    public async Task A_disconnected_controller_reads_stale_until_its_next_report()
    {
        var stream = new FakeReportStream();
        var refresh = new RefreshRequests();
        var wakes = 0;
        refresh.Requested += (_, _) => Interlocked.Increment(ref wakes);
        using var protocol = new ValveProtocol(refresh, null, null);
        var channel = Channel(stream);

        stream.Push(BatteryReport(1, 70));
        _ = await protocol.ReadAsync(channel, protocol.Devices[0], CancellationToken.None);
        stream.Push([0x79, 1]);
        await WaitUntilAsync(() => Volatile.Read(ref wakes) >= 2);
        var off = await protocol.ReadAsync(channel, protocol.Devices[0], CancellationToken.None);

        stream.Push([0x79, 2]);
        stream.Push(BatteryReport(1, 69));
        await WaitUntilAsync(() => Volatile.Read(ref wakes) >= 4);
        var back = await protocol.ReadAsync(channel, protocol.Devices[0], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(off.IsStale, Is.True);
            Assert.That(off.Percent, Is.EqualTo(70));
            Assert.That(back.IsStale, Is.False);
            Assert.That(back.Percent, Is.EqualTo(69));
        }
    }

    [Test]
    public async Task All_puck_slots_are_probed_at_once()
    {
        var slots = Enumerable.Range(2, 4).ToDictionary(i => $"slot{i}", _ => new FakeReportStream());
        var opened = new ConcurrentBag<string>();
        var transport = new FakeTransport(path =>
        {
            opened.Add(path);
            return slots[path];
        })
        {
            Candidates =
            [
                .. slots.Keys.Select((path, i) =>
                    new HidCandidate(path, 0x28DE, ValveProtocol.PuckProductId, i + 2, "Puck", 0, OutputReportLength: 64, UsagePage: 0xFF00, Usage: 0x0002)
                ),
            ],
        };
        using var protocol = new ValveProtocol(new RefreshRequests(), null, null);
        var family = new HidFamily([protocol], transport, Serilog.Core.Logger.None);
        var slot = new BatterySlot("pad", "Pad", BatterySourceKind.Controller, DeviceType.Catalog);

        var discovery = family.DiscoverAsync([(slot, family.Models[0])], CancellationToken.None).AsTask();
        await WaitUntilAsync(() => opened.Count == 4);
        slots["slot4"].Push(BatteryReport(2, 55));
        var sources = await discovery.WaitAsync(TimeSpan.FromSeconds(3));
        var reading = await sources[0].ReadAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Percent, Is.EqualTo(55));
            Assert.That(opened, Has.Count.EqualTo(4));
        }
    }

    [Test]
    public void A_controller_that_cannot_be_opened_fails_the_read()
    {
        using var protocol = new ValveProtocol(new RefreshRequests(), null, null);
        var channel = new HidChannel(new FakeTransport(_ => throw new IOException("gone")), "p", 0x1304, HidReportKind.InputOutput);

        Assert.That(
            async () => await protocol.ReadAsync(channel, protocol.Devices[0], CancellationToken.None),
            Throws.InstanceOf<IOException>()
        );
    }

    private static HidChannel Channel(FakeReportStream stream) =>
        new(new FakeTransport(_ => stream), "p", ValveProtocol.PuckProductId, HidReportKind.InputOutput);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "Timed out.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeReportStream : IReportStream
    {
        private readonly BlockingCollection<byte[]> _reports = new();

        public int WriteCount { get; private set; }

        public void Push(byte[] report) => _reports.Add(report);

        public int OutputReportLength(byte reportId) => 64;

        public void Write(byte[] report) => WriteCount++;

        public byte[]? Read(TimeSpan timeout) => _reports.TryTake(out var report, timeout) ? report : null;

        public byte[]? GetInputReport(byte reportId) => null;

        public void Dispose() { }
    }

    private sealed class FakeTransport(Func<string, IReportStream> openStream) : IHidTransport
    {
        public IReadOnlyList<HidCandidate> Candidates { get; init; } = [];

        public IReportStream OpenReportStream(string devicePath) => openStream(devicePath);

        public IReadOnlyList<HidCandidate> FindCandidates(int vendorId, int productId, int? interfaceNumber, int minFeatureReportLength) =>
            [.. Candidates.Where(c => c.ProductId == productId)];

        public IReadOnlyList<HidCandidate> ListFeatureReportDevices() => [];

        public Task<byte[]> ExchangeAsync(string devicePath, byte[] request, Func<byte[], bool> isComplete, TimeSpan budget, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<byte[]> ExchangeReportsAsync(string devicePath, byte[] request, Func<byte[], bool> isComplete, TimeSpan budget, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<byte[]> ExchangeGetInputReportAsync(string devicePath, byte[] request, Func<byte[], bool> isComplete, TimeSpan budget, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
