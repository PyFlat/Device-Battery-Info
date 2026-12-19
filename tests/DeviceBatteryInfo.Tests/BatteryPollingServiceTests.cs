using DeviceBatteryInfo.Core;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class BatteryPollingServiceTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static BatteryReading Discharging(int percent) =>
        BatteryReading.FromPercent(percent, BatteryStatus.Discharging);

    [Test]
    public async Task A_poll_reads_every_discovered_source_into_the_registry()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        var headset = new ScriptedSource(
            "headset",
            BatteryReading.FromPercent(40, BatteryStatus.Charging)
        );
        using var harness = new Harness([new ListProvider(mouse, headset)]);

        await harness.StartAsync();
        await harness.NextPollAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Registry.TryGet("mouse", out var mouseSnapshot), Is.True);
            Assert.That(mouseSnapshot.Reading.Percent, Is.EqualTo(80));
            Assert.That(harness.Registry.TryGet("headset", out var headsetSnapshot), Is.True);
            Assert.That(headsetSnapshot.Reading.IsCharging, Is.True);
        }
    }

    [Test]
    public async Task A_source_offered_by_two_providers_is_read_once()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        using var harness = new Harness([new ListProvider(mouse), new ListProvider(mouse)]);

        await harness.StartAsync();
        await harness.NextPollAsync();

        Assert.That(mouse.Reads, Is.EqualTo(1));
    }

    [Test]
    public async Task A_failing_provider_does_not_stop_the_others()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        using var harness = new Harness([new FailingProvider(), new ListProvider(mouse)]);

        await harness.StartAsync();
        await harness.NextPollAsync();

        Assert.That(harness.Registry.TryGet("mouse", out _), Is.True);
    }

    [Test]
    public async Task A_failing_source_turns_stale_after_the_configured_failures_and_recovers()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        using var harness = new Harness(
            [new ListProvider(mouse)],
            new BatteryPluginOptions { StaleAfterFailures = 2 }
        );

        await harness.StartAsync();
        await harness.NextPollAsync();

        mouse.Fail = true;
        await harness.RefreshAsync();
        Assert.That(
            harness.Snapshot("mouse").IsStale,
            Is.False,
            "one failure keeps the last reading"
        );

        await harness.RefreshAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Snapshot("mouse").IsStale, Is.True);
            Assert.That(harness.Snapshot("mouse").Reading.Percent, Is.EqualTo(80));
        }

        mouse.Fail = false;
        mouse.Reading = Discharging(79);
        await harness.RefreshAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Snapshot("mouse").IsStale, Is.False);
            Assert.That(harness.Snapshot("mouse").Reading.Percent, Is.EqualTo(79));
        }
    }

    [Test]
    public async Task A_read_that_outlasts_the_timeout_counts_as_a_failure()
    {
        var slow = new ScriptedSource("slow", Discharging(50))
        {
            Hang = true,
        };
        using var harness = new Harness(
            [new ListProvider(slow)],
            new BatteryPluginOptions { StaleAfterFailures = 1, ReadTimeoutSeconds = 2 }
        );

        await harness.StartAsync();
        await harness.NextPollAsync();

        Assert.That(harness.Snapshot("slow").IsStale, Is.True);
    }

    [Test]
    public async Task A_source_that_is_no_longer_discovered_leaves_the_registry()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        var provider = new ListProvider(mouse);
        using var harness = new Harness([provider]);

        await harness.StartAsync();
        await harness.NextPollAsync();
        Assert.That(harness.Registry.TryGet("mouse", out _), Is.True);

        provider.Sources = [];
        await harness.RefreshAsync();

        Assert.That(harness.Registry.TryGet("mouse", out _), Is.False);
    }

    [Test]
    public async Task A_refresh_request_from_a_source_starts_the_next_poll_right_away()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        using var harness = new Harness([new ListProvider(mouse)]);

        await harness.StartAsync();
        await harness.NextPollAsync();

        var next = harness.NextPollAsync();
        harness.Requests.Request();
        harness.Requests.Request();
        await next;

        Assert.That(mouse.Reads, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public async Task Stopping_ends_the_loop_and_ignores_later_refresh_requests()
    {
        var mouse = new ScriptedSource("mouse", Discharging(80));
        using var harness = new Harness([new ListProvider(mouse)]);

        await harness.StartAsync();
        await harness.NextPollAsync();
        await harness.Service.StopAsync(CancellationToken.None);
        var reads = mouse.Reads;

        harness.Requests.Request();
        await Task.Delay(200);

        Assert.That(mouse.Reads, Is.EqualTo(reads));
    }

    private sealed class Harness : IDisposable
    {
        private readonly SemaphoreSlim _polled = new(0);

        public Harness(
            IEnumerable<IBatterySourceProvider> providers,
            BatteryPluginOptions? options = null
        )
        {
            Registry = new BatteryRegistry(TimeProvider.System);
            Requests = new RefreshRequests();
            Service = new BatteryPollingService(
                providers,
                Registry,
                new ChargingInference(Registry, TimeProvider.System),
                new StaticOptionsMonitor<BatteryPluginOptions>(
                    options ?? new BatteryPluginOptions()
                ),
                Requests,
                Serilog.Core.Logger.None
            );
            Service.Polled += (_, _) => _polled.Release();
        }

        public BatteryRegistry Registry { get; }

        public RefreshRequests Requests { get; }

        public BatteryPollingService Service { get; }

        public Task StartAsync() => Service.StartAsync(CancellationToken.None);

        public async Task NextPollAsync()
        {
            while (_polled.CurrentCount > 0)
            {
                await _polled.WaitAsync();
            }

            Assert.That(await _polled.WaitAsync(Wait), Is.True, "no poll cycle finished in time");
        }

        public async Task RefreshAsync()
        {
            var next = NextPollAsync();
            Service.RequestRefresh();
            await next;
        }

        public BatterySnapshot Snapshot(string id)
        {
            Assert.That(
                Registry.TryGet(id, out var snapshot),
                Is.True,
                $"{id} is not in the registry"
            );
            return snapshot;
        }

        public void Dispose()
        {
            Service.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            Service.Dispose();
            _polled.Dispose();
        }
    }

    private sealed class ScriptedSource(string id, BatteryReading reading) : IBatterySource
    {
        private int _reads;

        public BatteryReading Reading { get; set; } = reading;

        public bool Fail { get; set; }

        public bool Hang { get; set; }

        public int Reads => Volatile.Read(ref _reads);

        public string Id => id;

        public string DisplayName => id;

        public BatterySourceKind Kind => BatterySourceKind.Mouse;

        public async ValueTask<BatteryReading> ReadAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Fail ? throw new InvalidOperationException("Device did not answer.") : Reading;
        }
    }

    private sealed class ListProvider(params IBatterySource[] sources) : IBatterySourceProvider
    {
        public IReadOnlyList<IBatterySource> Sources { get; set; } = sources;

        public ValueTask<IReadOnlyList<IBatterySource>> DiscoverAsync(
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Sources);
    }

    private sealed class FailingProvider : IBatterySourceProvider
    {
        public ValueTask<IReadOnlyList<IBatterySource>> DiscoverAsync(
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("Enumeration failed.");
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
