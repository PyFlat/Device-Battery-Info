using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Bluetooth;
using DeviceBatteryInfo.Sources.SystemBattery;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class PmsetBatteryParserTests
{
    private static string Output(string line, string source = "Battery Power") =>
        $"Now drawing from '{source}'\n -InternalBattery-0 (id=38273123)\t{line}\n";

    [Test]
    public void Reads_a_discharging_battery_with_time_remaining()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("80%; discharging; 1:43 remaining present: true")
        );

        Assert.That(reading, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Percent, Is.EqualTo(80));
            Assert.That(reading.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(reading.TimeToEmpty, Is.EqualTo(new TimeSpan(1, 43, 0)));
            Assert.That(reading.TimeToFull, Is.Null);
        }
    }

    [Test]
    public void Reads_a_charging_battery_with_time_to_full()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("64%; charging; 0:52 remaining present: true", "AC Power")
        );

        Assert.That(reading, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Status, Is.EqualTo(BatteryStatus.Charging));
            Assert.That(reading.TimeToFull, Is.EqualTo(new TimeSpan(0, 52, 0)));
            Assert.That(reading.TimeToEmpty, Is.Null);
        }
    }

    [Test]
    public void Finishing_charge_is_still_charging()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("97%; finishing charge; 0:10 remaining present: true", "AC Power")
        );

        Assert.That(reading?.Status, Is.EqualTo(BatteryStatus.Charging));
    }

    [Test]
    public void A_missing_estimate_leaves_the_time_empty()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("55%; discharging; (no estimate) present: true")
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading?.Percent, Is.EqualTo(55));
            Assert.That(reading?.TimeToEmpty, Is.Null);
        }
    }

    [Test]
    public void Charged_is_full_without_a_time()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("100%; charged; 0:00 remaining present: true", "AC Power")
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading?.Status, Is.EqualTo(BatteryStatus.Full));
            Assert.That(reading?.TimeToFull, Is.Null);
        }
    }

    [Test]
    public void A_battery_held_below_full_on_ac_is_unknown_not_charging()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("80%; AC attached; not charging present: true", "AC Power")
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading?.Percent, Is.EqualTo(80));
            Assert.That(reading?.Status, Is.EqualTo(BatteryStatus.Unknown));
        }
    }

    [Test]
    public void A_battery_at_full_on_ac_that_is_not_charging_is_full()
    {
        var reading = PmsetBatteryParser.Parse(
            Output("100%; AC attached; not charging present: true", "AC Power")
        );

        Assert.That(reading?.Status, Is.EqualTo(BatteryStatus.Full));
    }

    [Test]
    public void A_desktop_without_an_internal_battery_has_none()
    {
        Assert.That(PmsetBatteryParser.Parse("Now drawing from 'AC Power'\n"), Is.Null);
    }

    [Test]
    public void An_absent_battery_has_none()
    {
        Assert.That(
            PmsetBatteryParser.Parse(Output("0%; discharging; (no estimate) present: false")),
            Is.Null
        );
    }

    [Test]
    public void Unrecognised_output_has_none()
    {
        Assert.That(PmsetBatteryParser.Parse("pmset: command not found"), Is.Null);
    }
}

[TestFixture]
public sealed class PmsetAccessoryParserTests
{
    [Test]
    public void Reads_a_wireless_accessory_from_the_real_output()
    {
        var devices = PmsetAccessoryParser.Parse(
            "Now drawing from 'Battery Power'\n -InternalBattery-0 (id=38273123)\t66%; discharging; 2:22 remaining present: true\n"
                + " -MX Master 3S B (id=2048924894)\t15%; \n"
                + " -AirPods Pro #2 Case (id=1)\t90%; discharging present: true\n"
        );

        Assert.That(
            devices,
            Is.EqualTo(
                new[]
                {
                    new AccessoryReading("MX Master 3S B", "15%"),
                    new AccessoryReading("AirPods Pro #2 Case", "90%", BatteryStatus.Discharging),
                }
            )
        );
    }

    [Test]
    public void Reads_the_charging_state_of_the_real_output()
    {
        var devices = PmsetAccessoryParser.Parse(
            "Now drawing from 'AC Power'\n -InternalBattery-0 (id=23789667)\t80%; AC attached; not charging present: true\n"
                + " -Magic Trackpad 2 (id=1133576193)\t54%; discharging present: true\n"
                + " -Magic Keyboard (id=1133576194)\t35%; charging present: true\n"
        );

        Assert.That(
            devices,
            Is.EqualTo(
                new[]
                {
                    new AccessoryReading("Magic Trackpad 2", "54%", BatteryStatus.Discharging),
                    new AccessoryReading("Magic Keyboard", "35%", BatteryStatus.Charging),
                }
            )
        );
    }

    [Test]
    public void A_line_without_a_name_is_ignored_so_it_cannot_replace_the_named_one()
    {
        var devices = PmsetAccessoryParser.Parse(
            " -Magic Keyboard (id=1133576194)\t35%; charging present: true\n"
                + " - (id=1133576194)\t34%; AC attached; not charging present: true\n"
        );

        Assert.That(devices, Is.EqualTo(new[] { new AccessoryReading("Magic Keyboard", "35%", BatteryStatus.Charging) }));
    }

    [TestCase("54%; AC attached; not charging present: true")]
    [TestCase("54%; some new state present: true")]
    [TestCase("54%; ")]
    [TestCase("54%")]
    public void A_state_that_is_not_known_stays_unknown(string line)
    {
        var devices = PmsetAccessoryParser.Parse($" -Keyboard (id=1)\t{line}\n");

        Assert.That(devices, Is.EqualTo(new[] { new AccessoryReading("Keyboard", "54%") }));
    }

    [Test]
    public void Output_without_accessories_is_empty()
    {
        Assert.That(PmsetAccessoryParser.Parse("Now drawing from 'AC Power'\n"), Is.Empty);
    }
}

[TestFixture]
public sealed class IoregAccessoryParserTests
{
    private const string Output = """
        +-o AppleDeviceManagementHIDEventService  <class AppleDeviceManagementHIDEventService, id 0x100054111>
            {
              "DeviceAddress" = "3c-7d-0a-5c-02-00"
              "Product" = "Magic Trackpad 2"
              "BatteryPercent" = 54
            }
        +-o AppleDeviceManagementHIDEventService  <class AppleDeviceManagementHIDEventService, id 0x1000563d5>
            {
              "DeviceAddress" = "1c-57-dc-87-00-e0"
              "Product" = ""
              "BatteryPercent" = 32
            }
        """;

    [Test]
    public void Reads_each_accessory_by_its_normalized_address()
    {
        Assert.That(
            IoregAccessoryParser.Parse(Output),
            Is.EqualTo(new[] { new AccessoryReading("3C7D0A5C0200", "54%"), new AccessoryReading("1C57DC8700E0", "32%") })
        );
    }

    [Test]
    public void The_status_flags_of_a_charging_and_a_discharging_accessory_are_read()
    {
        var devices = IoregAccessoryParser.Parse(
            """
            +-o AppleDeviceManagementHIDEventService
                {
                  "DeviceAddress" = "1c-57-dc-87-00-e0"
                  "BatteryPercent" = 35
                  "BatteryStatusFlags" = 3
                }
            +-o AppleDeviceManagementHIDEventService
                {
                  "DeviceAddress" = "3c-7d-0a-5c-02-00"
                  "BatteryPercent" = 54
                  "BatteryStatusFlags" = 0
                }
            """
        );

        Assert.That(
            devices,
            Is.EqualTo(
                new[]
                {
                    new AccessoryReading("1C57DC8700E0", "35%", BatteryStatus.Charging),
                    new AccessoryReading("3C7D0A5C0200", "54%", BatteryStatus.Discharging),
                }
            )
        );
    }

    [TestCase("\"BatteryStatusFlags\" = 1")]
    [TestCase("\"BatteryStatusFlags\" = 12")]
    [TestCase("\"Product\" = \"Keyboard\"")]
    public void Flags_that_are_not_known_to_mean_anything_stay_unknown(string property)
    {
        var devices = IoregAccessoryParser.Parse(
            $"+-o AppleDeviceManagementHIDEventService\n  \"DeviceAddress\" = \"aa-bb\"\n  \"BatteryPercent\" = 50\n  {property}\n"
        );

        Assert.That(devices.Single().Status, Is.EqualTo(BatteryStatus.Unknown));
    }

    [Test]
    public void An_accessory_without_an_address_is_skipped()
    {
        Assert.That(
            IoregAccessoryParser.Parse("+-o AppleHSBluetoothDevice\n  \"BatteryPercent\" = 80\n"),
            Is.Empty
        );
    }

    [Test]
    public void Profiler_and_ioreg_addresses_normalize_to_the_same_key()
    {
        Assert.That(
            IoregAccessoryParser.NormalizeAddress("1C:57:DC:87:00:E0"),
            Is.EqualTo(IoregAccessoryParser.NormalizeAddress("1c-57-dc-87-00-e0"))
        );
    }
}

[TestFixture]
public sealed class SystemProfilerBluetoothParserTests
{
    private const string Nbsp = " ";

    private static string Json(string connected, string notConnected = "[]") =>
        $$$"""
        {"SPBluetoothDataType":[{"controller_properties":{"controller_state":"attrib_on"},
        "device_connected":{{{connected}}},"device_not_connected":{{{notConnected}}}}]}
        """;

    [Test]
    public void Reads_the_main_battery_of_a_connected_device()
    {
        var devices = SystemProfilerBluetoothParser.ParseConnected(
            Json($$$"""[{"Headset":{"device_batteryLevelMain":"85{{{Nbsp}}}%","device_minorType":"Headphones"}}]""")
        );

        Assert.That(devices, Is.EqualTo(new[] { ("Headset", (string?)null, (string?)$"85{Nbsp}%") }));
        Assert.That(BluetoothBatteryParser.ParsePercent(devices[0].RawBattery), Is.EqualTo(85));
    }

    [Test]
    public void The_lower_earbud_is_the_battery_and_the_case_is_ignored()
    {
        var devices = SystemProfilerBluetoothParser.ParseConnected(
            Json(
                """[{"Buds":{"device_batteryLevelLeft":"80%","device_batteryLevelRight":"65%","device_batteryLevelCase":"20%"}}]"""
            )
        );

        Assert.That(BluetoothBatteryParser.ParsePercent(devices.Single().RawBattery), Is.EqualTo(65));
    }

    [Test]
    public void An_unreadable_main_level_falls_back_to_the_earbuds()
    {
        var devices = SystemProfilerBluetoothParser.ParseConnected(
            Json("""[{"Buds":{"device_batteryLevelMain":"n/a","device_batteryLevelLeft":"40%"}}]""")
        );

        Assert.That(BluetoothBatteryParser.ParsePercent(devices.Single().RawBattery), Is.EqualTo(40));
    }

    [Test]
    public void A_case_alone_is_no_battery()
    {
        var devices = SystemProfilerBluetoothParser.ParseConnected(
            Json("""[{"Buds":{"device_batteryLevelCase":"90%"}}]""")
        );

        Assert.That(devices.Single().RawBattery, Is.Null);
    }

    [Test]
    public void A_connected_device_without_battery_keys_is_still_listed()
    {
        var devices = SystemProfilerBluetoothParser.ParseConnected(
            Json("""[{"Speaker":{"device_address":"AA:BB:CC:DD:EE:FF"}}]""")
        );

        Assert.That(devices, Is.EqualTo(new[] { ("Speaker", (string?)"AA:BB:CC:DD:EE:FF", (string?)null) }));
    }

    [Test]
    public void Disconnected_devices_keep_a_stale_battery_that_is_never_read()
    {
        var devices = SystemProfilerBluetoothParser.ParseConnected(
            Json("[]", """[{"Old buds":{"device_batteryLevelLeft":"80%"}}]""")
        );

        Assert.That(devices, Is.Empty);
    }

    [Test]
    public void Not_connected_devices_are_listed_by_name_and_address_without_a_battery()
    {
        var devices = SystemProfilerBluetoothParser.ParseNotConnected(
            Json(
                "[]",
                """[{"Magic Keyboard":{"device_address":"1C:57:DC:87:00:E0","device_batteryLevelMain":"20%"}},{"Old buds":{}}]"""
            )
        );

        Assert.That(
            devices,
            Is.EqualTo(new[] { ("Magic Keyboard", (string?)"1C:57:DC:87:00:E0"), ("Old buds", (string?)null) })
        );
    }

    [Test]
    public void No_connected_key_means_no_devices()
    {
        Assert.That(
            SystemProfilerBluetoothParser.ParseConnected(
                """{"SPBluetoothDataType":[{"device_not_connected":[]}]}"""
            ),
            Is.Empty
        );
    }

    [Test]
    public void Malformed_json_throws()
    {
        Assert.Catch<System.Text.Json.JsonException>(() =>
            SystemProfilerBluetoothParser.ParseConnected("not json")
        );
    }
}

[TestFixture]
public sealed class MacBluetoothBatteryReaderTests
{
    private const string Connected =
        """{"SPBluetoothDataType":[{"device_connected":[{"Headset":{"device_batteryLevelMain":"70%"}}]}]}""";

    private static Task<string> NoAccessories(CancellationToken cancellationToken) =>
        Task.FromResult("Now drawing from 'Battery Power'\n");

    private sealed class Runner(Func<int, CancellationToken, Task<string>> run)
    {
        private int _calls;

        public int Calls => _calls;

        public Task<string> RunAsync(CancellationToken cancellationToken) =>
            run(Interlocked.Increment(ref _calls), cancellationToken);
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;

        public override long GetTimestamp() => _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    [Test]
    public async Task Concurrent_reads_share_one_process()
    {
        var runner = new Runner(async (_, ct) =>
        {
            await Task.Delay(50, ct);
            return Connected;
        });
        using var reader = new MacBluetoothBatteryReader(Serilog.Core.Logger.None, runner.RunAsync, NoAccessories);

        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 4)
                .Select(_ => reader.ReadRawAsync("Headset", CancellationToken.None))
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runner.Calls, Is.EqualTo(1));
            Assert.That(results, Is.All.EqualTo("70%"));
        }
    }

    [Test]
    public async Task A_snapshot_expires_after_its_lifetime()
    {
        var time = new ManualTime();
        var runner = new Runner((_, _) => Task.FromResult(Connected));
        using var reader = new MacBluetoothBatteryReader(Serilog.Core.Logger.None, runner.RunAsync, NoAccessories, time);

        await reader.ReadRawAsync("Headset", CancellationToken.None);
        await reader.ReadRawAsync("Headset", CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(6));
        await reader.ReadRawAsync("Headset", CancellationToken.None);

        Assert.That(runner.Calls, Is.EqualTo(2));
    }

    [Test]
    public async Task A_failed_fetch_is_not_cached_and_the_next_caller_retries()
    {
        var runner = new Runner((call, _) =>
            call == 1
                ? throw new InvalidOperationException("system_profiler exited with 1")
                : Task.FromResult(Connected)
        );
        using var reader = new MacBluetoothBatteryReader(Serilog.Core.Logger.None, runner.RunAsync, NoAccessories);

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await reader.ReadRawAsync("Headset", CancellationToken.None)
        );
        var raw = await reader.ReadRawAsync("Headset", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(raw, Is.EqualTo("70%"));
            Assert.That(runner.Calls, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task A_cancelled_caller_does_not_fail_the_one_waiting_behind_it()
    {
        var release = new TaskCompletionSource();
        var runner = new Runner(async (call, ct) =>
        {
            if (call == 1)
            {
                await release.Task.WaitAsync(ct);
            }

            return Connected;
        });
        using var reader = new MacBluetoothBatteryReader(Serilog.Core.Logger.None, runner.RunAsync, NoAccessories);
        using var cancel = new CancellationTokenSource();

        var first = reader.ReadRawAsync("Headset", cancel.Token);
        var second = reader.ReadRawAsync("Headset", CancellationToken.None);
        await cancel.CancelAsync();

        Assert.ThrowsAsync<TaskCanceledException>(async () => await first);
        Assert.That(await second, Is.EqualTo("70%"));
    }

    [Test]
    public async Task The_picker_always_fetches_fresh()
    {
        var runner = new Runner((_, _) => Task.FromResult(Connected));
        using var reader = new MacBluetoothBatteryReader(Serilog.Core.Logger.None, runner.RunAsync, NoAccessories);

        await reader.ReadRawAsync("Headset", CancellationToken.None);
        var devices = await reader.ListDevicesAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runner.Calls, Is.EqualTo(2));
            Assert.That(devices.Select(d => d.Name), Is.EqualTo(new[] { "Headset" }));
        }
    }

    [Test]
    public async Task A_connected_device_without_a_profiler_battery_takes_it_from_the_accessory_list()
    {
        var runner = new Runner((_, _) =>
            Task.FromResult("""{"SPBluetoothDataType":[{"device_connected":[{"Mouse":{"device_minorType":"Mouse"}}]}]}""")
        );
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            runner.RunAsync,
            _ => Task.FromResult("Now drawing from 'Battery Power'\n -Mouse (id=2048924894)\t15%; \n")
        );

        var devices = await reader.ListDevicesAsync(CancellationToken.None);

        Assert.That(devices, Is.EqualTo(new[] { ("Mouse", (string?)"15%") }));
        Assert.That(await reader.ReadRawAsync("Mouse", CancellationToken.None), Is.EqualTo("15%"));
    }

    [Test]
    public async Task The_profiler_battery_wins_and_an_accessory_that_is_not_connected_is_never_listed()
    {
        var runner = new Runner((_, _) => Task.FromResult(Connected));
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            runner.RunAsync,
            _ =>
                Task.FromResult(
                    " -Headset (id=1)\t99%; \n -AirPods #2 (id=2)\t80%; charging\n -AirPods #2 Case (id=3)\t90%; discharging\n"
                )
        );

        var devices = await reader.ListDevicesAsync(CancellationToken.None);

        Assert.That(devices, Is.EqualTo(new[] { ("Headset", (string?)"70%") }));
    }

    [Test]
    public async Task A_device_pmset_lists_without_a_name_takes_its_level_from_ioreg_by_address()
    {
        var runner = new Runner((_, _) =>
            Task.FromResult(
                """{"SPBluetoothDataType":[{"device_connected":[{"Magic Keyboard":{"device_address":"1C:57:DC:87:00:E0","device_minorType":"Keyboard"}}]}]}"""
            )
        );
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            runner.RunAsync,
            _ => Task.FromResult("Now drawing from 'AC Power'\n - (id=1133576192)\t32%; discharging present: true\n"),
            runIoregAccessories: _ =>
                Task.FromResult("+-o AppleDeviceManagementHIDEventService\n  \"DeviceAddress\" = \"1c-57-dc-87-00-e0\"\n  \"BatteryPercent\" = 32\n")
        );

        Assert.That(await reader.ReadRawAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo("32%"));
    }

    private const string Keyboard =
        """{"SPBluetoothDataType":[{"device_connected":[{"Magic Keyboard":{"device_address":"1C:57:DC:87:00:E0"}}]}]}""";

    private static MacBluetoothBatteryReader ReaderFor(string profiler, string pmset, string? ioreg = null) =>
        new(
            Serilog.Core.Logger.None,
            _ => Task.FromResult(profiler),
            _ => Task.FromResult(pmset),
            runIoregAccessories: ioreg is null ? null : _ => Task.FromResult(ioreg)
        );

    [Test]
    public async Task The_charging_state_comes_from_the_named_accessory_line()
    {
        using var reader = ReaderFor(
            Keyboard,
            " -Magic Keyboard (id=1133576194)\t35%; charging present: true\n"
                + " - (id=1133576194)\t34%; AC attached; not charging present: true\n"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ReadRawAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo("35%"));
            Assert.That(await reader.ReadStatusAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo(BatteryStatus.Charging));
        }
    }

    [Test]
    public async Task A_device_matched_by_address_takes_its_charging_state_from_ioreg()
    {
        using var reader = ReaderFor(
            Keyboard,
            "Now drawing from 'AC Power'\n - (id=1133576194)\t34%; AC attached; not charging present: true\n",
            "+-o AppleDeviceManagementHIDEventService\n  \"DeviceAddress\" = \"1c-57-dc-87-00-e0\"\n  \"BatteryPercent\" = 35\n  \"BatteryStatusFlags\" = 3\n"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ReadRawAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo("35%"));
            Assert.That(await reader.ReadStatusAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo(BatteryStatus.Charging));
        }
    }

    [Test]
    public async Task A_profiler_level_keeps_the_state_of_the_matching_accessory_line()
    {
        using var reader = ReaderFor(Connected, " -Headset (id=1)\t99%; discharging present: true\n");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ReadRawAsync("Headset", CancellationToken.None), Is.EqualTo("70%"));
            Assert.That(await reader.ReadStatusAsync("Headset", CancellationToken.None), Is.EqualTo(BatteryStatus.Discharging));
        }
    }

    [Test]
    public async Task A_device_without_an_accessory_line_has_no_known_state()
    {
        using var reader = ReaderFor(Connected, "Now drawing from 'Battery Power'\n");

        Assert.That(await reader.ReadStatusAsync("Headset", CancellationToken.None), Is.EqualTo(BatteryStatus.Unknown));
    }

    [Test]
    public async Task A_failing_accessory_command_leaves_the_state_unknown()
    {
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            _ => Task.FromResult(Connected),
            _ => throw new InvalidOperationException("pmset exited with 1")
        );

        Assert.That(await reader.ReadStatusAsync("Headset", CancellationToken.None), Is.EqualTo(BatteryStatus.Unknown));
    }

    [Test]
    public async Task Ioreg_is_not_run_when_every_device_already_has_a_level()
    {
        var ioreg = new Runner((_, _) => Task.FromResult(""));
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            new Runner((_, _) => Task.FromResult(Connected)).RunAsync,
            NoAccessories,
            runIoregAccessories: ioreg.RunAsync
        );

        await reader.ListDevicesAsync(CancellationToken.None);

        Assert.That(ioreg.Calls, Is.Zero);
    }

    [Test]
    public async Task A_failing_ioreg_leaves_the_device_without_a_level()
    {
        var runner = new Runner((_, _) =>
            Task.FromResult("""{"SPBluetoothDataType":[{"device_connected":[{"Keyboard":{"device_address":"AA:BB:CC:DD:EE:FF"}}]}]}""")
        );
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            runner.RunAsync,
            NoAccessories,
            runIoregAccessories: _ => throw new InvalidOperationException("ioreg exited with 1")
        );

        Assert.That(await reader.ReadRawAsync("Keyboard", CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task A_failing_accessory_command_keeps_the_profiler_list()
    {
        var runner = new Runner((_, _) => Task.FromResult(Connected));
        using var reader = new MacBluetoothBatteryReader(
            Serilog.Core.Logger.None,
            runner.RunAsync,
            _ => throw new InvalidOperationException("pmset exited with 1")
        );

        Assert.That(await reader.ReadRawAsync("Headset", CancellationToken.None), Is.EqualTo("70%"));
    }

    private const string KeyboardOnUsb =
        """{"SPBluetoothDataType":[{"device_not_connected":[{"Magic Keyboard":{"device_address":"1C:57:DC:87:00:E0","device_batteryLevelMain":"20%"}}]}]}""";

    [Test]
    public async Task A_keyboard_charging_over_usb_reads_from_its_named_accessory_line()
    {
        using var reader = ReaderFor(
            KeyboardOnUsb,
            " -Magic Keyboard (id=1133576194)\t35%; charging present: true\n"
                + " - (id=1133576194)\t34%; AC attached; not charging present: true\n"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ListDevicesAsync(CancellationToken.None), Is.EqualTo(new[] { ("Magic Keyboard", (string?)"35%") }));
            Assert.That(await reader.ReadStatusAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo(BatteryStatus.Charging));
        }
    }

    [Test]
    public async Task A_keyboard_charging_over_usb_reads_from_ioreg_by_address()
    {
        using var reader = ReaderFor(
            KeyboardOnUsb,
            " - (id=1133576194)\t34%; AC attached; not charging present: true\n",
            "+-o AppleDeviceManagementHIDEventService\n  \"DeviceAddress\" = \"1c-57-dc-87-00-e0\"\n  \"BatteryPercent\" = 35\n  \"BatteryStatusFlags\" = 3\n"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ReadRawAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo("35%"));
            Assert.That(await reader.ReadStatusAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo(BatteryStatus.Charging));
        }
    }

    private const string TrackpadOnUsb =
        """{"SPBluetoothDataType":[{"device_not_connected":[{"Magic Trackpad 2":{"device_address":"3C:7D:0A:5C:02:00"}}]}]}""";

    private static string TrackpadIoreg(int flags) =>
        $"+-o AppleDeviceManagementHIDEventService\n  \"DeviceAddress\" = \"3c-7d-0a-5c-02-00\"\n  \"Product\" = \"Magic Trackpad\"\n  \"Transport\" = \"USB\"\n  \"BatteryPercent\" = 54\n  \"BatteryStatusFlags\" = {flags}\n";

    [Test]
    public async Task The_ioreg_state_of_the_address_wins_over_a_conflicting_name_matched_pmset_line()
    {
        using var reader = ReaderFor(
            TrackpadOnUsb,
            "Now drawing from 'AC Power'\n - (id=1133576193)\t57%; discharging present: true\n"
                + " -Magic Trackpad (id=1133576194)\t54%; charging present: true\n"
                + " -Magic Trackpad 2 (id=1133576194)\t54%; AC attached; not charging present: true\n",
            TrackpadIoreg(3)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ReadRawAsync("Magic Trackpad 2", CancellationToken.None), Is.EqualTo("54%"));
            Assert.That(await reader.ReadStatusAsync("Magic Trackpad 2", CancellationToken.None), Is.EqualTo(BatteryStatus.Charging));
        }
    }

    [Test]
    public async Task An_ioreg_state_that_is_not_known_keeps_the_pmset_state()
    {
        using var reader = ReaderFor(
            TrackpadOnUsb,
            " -Magic Trackpad 2 (id=1133576194)\t54%; charging present: true\n",
            TrackpadIoreg(7)
        );

        Assert.That(await reader.ReadStatusAsync("Magic Trackpad 2", CancellationToken.None), Is.EqualTo(BatteryStatus.Charging));
    }

    [TestCase("54%; AC attached; not charging present: true", BatteryStatus.Unknown)]
    [TestCase("100%; AC attached; not charging present: true", BatteryStatus.Full)]
    public async Task An_accessory_on_power_but_not_charging_is_not_discharging(string line, BatteryStatus expected)
    {
        using var reader = ReaderFor(TrackpadOnUsb, $" -Magic Trackpad 2 (id=1)\t{line}\n");

        Assert.That(await reader.ReadStatusAsync("Magic Trackpad 2", CancellationToken.None), Is.EqualTo(expected));
    }

    [Test]
    public async Task A_not_connected_device_without_a_live_entry_reads_as_nothing_despite_its_stale_level()
    {
        using var reader = ReaderFor(
            KeyboardOnUsb,
            "Now drawing from 'Battery Power'\n",
            "+-o AppleDeviceManagementHIDEventService\n  \"DeviceAddress\" = \"3c-7d-0a-5c-02-00\"\n  \"BatteryPercent\" = 54\n"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.ListDevicesAsync(CancellationToken.None), Is.Empty);
            Assert.That(await reader.ReadRawAsync("Magic Keyboard", CancellationToken.None), Is.Null);
            Assert.That(await reader.ReadStatusAsync("Magic Keyboard", CancellationToken.None), Is.EqualTo(BatteryStatus.Unknown));
        }
    }

    [Test]
    public async Task A_device_that_is_not_connected_reads_as_nothing()
    {
        var runner = new Runner((_, _) => Task.FromResult(Connected));
        using var reader = new MacBluetoothBatteryReader(Serilog.Core.Logger.None, runner.RunAsync, NoAccessories);

        Assert.That(await reader.ReadRawAsync("Other", CancellationToken.None), Is.Null);
    }
}

[TestFixture]
public sealed class SystemBatterySourceTests
{
    private sealed class FakeReader(BatteryReading? reading) : ISystemPowerReader
    {
        public int Calls { get; private set; }

        public Func<CancellationToken, ValueTask<BatteryReading?>>? Behaviour { get; set; }

        public ValueTask<BatteryReading?> ReadAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Behaviour?.Invoke(cancellationToken) ?? ValueTask.FromResult(reading);
        }
    }

    private static readonly BatterySlot Slot = new(
        "laptop",
        "Laptop",
        BatterySourceKind.System,
        DeviceType.System
    );

    private static DeviceCatalog Catalog()
    {
        var catalog = new DeviceCatalog();
        catalog.Set([Slot]);
        return catalog;
    }

    [Test]
    public void The_source_throws_when_the_computer_has_no_battery()
    {
        var source = new SystemBatterySource(new FakeReader(null), Slot);

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await source.ReadAsync(CancellationToken.None)
        );
    }

    [Test]
    public async Task The_source_returns_the_reader_value()
    {
        var reading = new BatteryReading { Percent = 42, Status = BatteryStatus.Discharging };
        var source = new SystemBatterySource(new FakeReader(reading), Slot);

        Assert.That(await source.ReadAsync(CancellationToken.None), Is.SameAs(reading));
    }

    [Test]
    public async Task A_computer_without_a_battery_offers_no_source_and_is_checked_again()
    {
        var reader = new FakeReader(null);
        var provider = new SystemBatterySourceProvider(reader, Catalog(), Serilog.Core.Logger.None);

        Assert.That(await provider.DiscoverAsync(CancellationToken.None), Is.Empty);
        Assert.That(await provider.DiscoverAsync(CancellationToken.None), Is.Empty);
        Assert.That(reader.Calls, Is.EqualTo(2));
    }

    [Test]
    public async Task Once_a_battery_was_seen_discovery_no_longer_reads_it()
    {
        var reader = new FakeReader(new BatteryReading { Percent = 50 });
        var provider = new SystemBatterySourceProvider(reader, Catalog(), Serilog.Core.Logger.None);

        Assert.That(await provider.DiscoverAsync(CancellationToken.None), Has.Count.EqualTo(1));
        Assert.That(await provider.DiscoverAsync(CancellationToken.None), Has.Count.EqualTo(1));
        Assert.That(reader.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task A_failing_reader_offers_no_source_and_does_not_throw_out_of_discovery()
    {
        var reader = new FakeReader(null)
        {
            Behaviour = _ => throw new InvalidOperationException("pmset exited with 1"),
        };
        var provider = new SystemBatterySourceProvider(reader, Catalog(), Serilog.Core.Logger.None);

        Assert.That(await provider.DiscoverAsync(CancellationToken.None), Is.Empty);
    }

    [Test]
    public async Task A_hung_reader_ends_at_the_probe_timeout_instead_of_stalling_discovery()
    {
        var reader = new FakeReader(null)
        {
            Behaviour = async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
        };
        var provider = new SystemBatterySourceProvider(reader, Catalog(), Serilog.Core.Logger.None)
        {
            ProbeTimeout = TimeSpan.FromMilliseconds(100),
        };

        Assert.That(await provider.DiscoverAsync(CancellationToken.None), Is.Empty);
    }

    [Test]
    public async Task A_caller_cancellation_still_cancels_discovery()
    {
        var reader = new FakeReader(null)
        {
            Behaviour = async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            },
        };
        var provider = new SystemBatterySourceProvider(reader, Catalog(), Serilog.Core.Logger.None);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await provider.DiscoverAsync(cancel.Token)
        );
    }
}

[TestFixture]
public sealed class BluetoothBatterySourceTests
{
    private sealed class FakeReader(string? raw, BatteryStatus status) : IBluetoothBatteryReader
    {
        public Task<string?> ReadRawAsync(string friendlyName, CancellationToken cancellationToken) =>
            Task.FromResult(raw);

        public Task<BatteryStatus> ReadStatusAsync(string friendlyName, CancellationToken cancellationToken) =>
            Task.FromResult(status);

        public Task<IReadOnlyList<(string Name, string? RawBattery)>> ListDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<(string Name, string? RawBattery)>>([]);
    }

    private sealed class LevelOnlyReader : IBluetoothBatteryReader
    {
        public Task<string?> ReadRawAsync(string friendlyName, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("40%");

        public Task<IReadOnlyList<(string Name, string? RawBattery)>> ListDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<(string Name, string? RawBattery)>>([]);
    }

    private static BatterySlot Slot() =>
        new("keyboard", "Keyboard", BatterySourceKind.Keyboard, DeviceType.Bluetooth, BluetoothFriendlyName: "Magic Keyboard");

    [TestCase(BatteryStatus.Charging)]
    [TestCase(BatteryStatus.Discharging)]
    [TestCase(BatteryStatus.Full)]
    public async Task A_state_the_system_reports_is_not_assumed(BatteryStatus status)
    {
        var reading = await new BluetoothBatterySource(new FakeReader("35%", status), Slot()).ReadAsync(
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Percent, Is.EqualTo(35));
            Assert.That(reading.Status, Is.EqualTo(status));
            Assert.That(reading.StatusIsAssumed, Is.False);
        }
    }

    [Test]
    public async Task An_unknown_state_is_assumed_to_be_discharging()
    {
        var reading = await new BluetoothBatterySource(new FakeReader("35%", BatteryStatus.Unknown), Slot()).ReadAsync(
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(reading.StatusIsAssumed, Is.True);
        }
    }

    [Test]
    public async Task A_reader_that_reports_no_state_keeps_the_assumption()
    {
        var reading = await new BluetoothBatterySource(new LevelOnlyReader(), Slot()).ReadAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reading.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(reading.StatusIsAssumed, Is.True);
        }
    }

    [Test]
    public void A_missing_level_still_fails_the_read()
    {
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new BluetoothBatterySource(new FakeReader(null, BatteryStatus.Charging), Slot()).ReadAsync(
                CancellationToken.None
            )
        );
    }
}
