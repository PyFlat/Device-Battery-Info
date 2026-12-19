using DeviceBatteryInfo.ConfigFlow;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Bluetooth;
using DeviceBatteryInfo.Sources.Hid;
using DeviceBatteryInfo.Sources.KdeConnect;
using MacroDeck.Plugin.Testing.Fakes;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class SystemDeviceDiscoveryTests
{
    [Test]
    public async Task Lists_kde_connect_devices_with_their_addresses_and_leaves_this_machine_out()
    {
        var phone = new KdeConnectAnnouncement(
            "phone-id",
            "Pixel 8",
            "phone",
            [new KdeConnectEndpoint("192.0.2.10", 1716), new KdeConnectEndpoint("fe80::1", 1716)]
        );
        var self = new KdeConnectAnnouncement(
            "self-id",
            "This PC",
            "desktop",
            [new KdeConnectEndpoint(System.Net.Dns.GetHostName(), 1716)]
        );

        var devices = await Discovery(kdeConnect: new FakeKdeConnectBrowser(phone, self))
            .ListKdeConnectDevicesAsync(CancellationToken.None);

        Assert.That(
            devices.Select(d => (d.DeviceId, d.Name, d.Type, string.Join(" ", d.Addresses))),
            Is.EqualTo(new[] { ("phone-id", "Pixel 8", "phone", "192.0.2.10:1716 [fe80::1]:1716") })
        );
    }

    [Test]
    public async Task Lists_bluetooth_devices_with_a_percent_where_the_system_reports_one()
    {
        var reader = new FakeBluetoothReader
        {
            Devices = [("WH-1000XM5", "80%"), ("Keyboard", null), ("Broken", "n/a")],
        };

        var devices = await Discovery(bluetooth: reader)
            .ListBluetoothDevicesAsync(CancellationToken.None);

        Assert.That(
            devices,
            Is.EqualTo(
                new[]
                {
                    new BluetoothDeviceCandidate("WH-1000XM5", 80),
                    new BluetoothDeviceCandidate("Keyboard", null),
                    new BluetoothDeviceCandidate("Broken", null),
                }
            )
        );
    }

    [Test]
    public async Task Lists_hid_devices_that_offer_feature_reports()
    {
        var transport = new ListingTransport(
            new HidCandidate("hid-viper", 0x1532, 0x00B7, 0, "Viper V3 Pro", 91),
            new HidCandidate("/dev/hidraw3", 0x046D, 0xC547, null, "Lightspeed Receiver", 20)
        );

        var devices = await Discovery(hid: transport).ListHidDevicesAsync(CancellationToken.None);

        Assert.That(
            devices,
            Is.EqualTo(
                new[]
                {
                    new DiscoveredHidDevice(0x1532, 0x00B7, 0, "Viper V3 Pro"),
                    new DiscoveredHidDevice(0x046D, 0xC547, null, "Lightspeed Receiver"),
                }
            )
        );
    }

    private static SystemDeviceDiscovery Discovery(
        IHidTransport? hid = null,
        IBluetoothBatteryReader? bluetooth = null,
        IKdeConnectBrowser? kdeConnect = null
    ) =>
        new(
            hid ?? new ListingTransport(),
            bluetooth ?? new FakeBluetoothReader(),
            new FakeAndroidDeviceManager(),
            kdeConnect ?? new FakeKdeConnectBrowser()
        );

    private sealed class ListingTransport(params HidCandidate[] candidates) : IHidTransport
    {
        public IReadOnlyList<HidCandidate> FindCandidates(
            int vendorId,
            int productId,
            int? interfaceNumber,
            int minFeatureReportLength
        ) => [];

        public IReadOnlyList<HidCandidate> ListFeatureReportDevices() => candidates;

        public Task<byte[]> ExchangeAsync(
            string devicePath,
            byte[] request,
            Func<byte[], bool> isComplete,
            TimeSpan budget,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<byte[]> ExchangeReportsAsync(
            string devicePath,
            byte[] request,
            Func<byte[], bool> isComplete,
            TimeSpan budget,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<byte[]> ExchangeGetInputReportAsync(
            string devicePath,
            byte[] request,
            Func<byte[], bool> isComplete,
            TimeSpan budget,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}

[TestFixture]
public sealed class BluetoothBatterySourceTests
{
    [Test]
    public async Task Only_bluetooth_entries_with_a_name_become_sources()
    {
        var catalog = new DeviceCatalog();
        catalog.Set(
            [
                new BatterySlot(
                    "headphones",
                    "Headphones",
                    BatterySourceKind.Headset,
                    DeviceType.Bluetooth,
                    BluetoothFriendlyName: "WH-1000XM5"
                ),
                new BatterySlot(
                    "nameless",
                    "Nameless",
                    BatterySourceKind.Other,
                    DeviceType.Bluetooth
                ),
                new BatterySlot("laptop", "Laptop", BatterySourceKind.System, DeviceType.System),
            ]
        );

        var sources = await new BluetoothBatterySourceProvider(new FakeBluetoothReader(), catalog)
            .DiscoverAsync(CancellationToken.None);

        Assert.That(sources.Single().Id, Is.EqualTo("headphones"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sources[0].DisplayName, Is.EqualTo("Headphones"));
            Assert.That(sources[0].Kind, Is.EqualTo(BatterySourceKind.Headset));
        }
    }

    [Test]
    public async Task Reads_the_level_by_friendly_name_and_leaves_the_status_to_inference()
    {
        var reader = new FakeBluetoothReader { Levels = { ["WH-1000XM5"] = "65%" } };

        var reading = await Source(reader).ReadAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Percent, Is.EqualTo(65));
            Assert.That(reading.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(reading.StatusIsAssumed, Is.True);
        }
    }

    [Test]
    public void A_device_without_a_level_fails_the_read()
    {
        var reader = new FakeBluetoothReader();

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Source(reader).ReadAsync(CancellationToken.None)
        );
    }

    private static BluetoothBatterySource Source(IBluetoothBatteryReader reader) =>
        new(
            reader,
            new BatterySlot(
                "headphones",
                "Headphones",
                BatterySourceKind.Headset,
                DeviceType.Bluetooth,
                BluetoothFriendlyName: "WH-1000XM5"
            )
        );
}

internal sealed class FakeBluetoothReader : IBluetoothBatteryReader
{
    public Dictionary<string, string?> Levels { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<(string Name, string? RawBattery)> Devices { get; set; } = [];

    public Task<string?> ReadRawAsync(string friendlyName, CancellationToken cancellationToken) =>
        Task.FromResult(Levels.GetValueOrDefault(friendlyName));

    public Task<IReadOnlyList<(string Name, string? RawBattery)>> ListDevicesAsync(
        CancellationToken cancellationToken
    ) => Task.FromResult(Devices);
}
