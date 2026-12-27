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
}
