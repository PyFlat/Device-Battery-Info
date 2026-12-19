using System.Text.Json;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.HostBatteries;
using DeviceBatteryInfo.Ui;
using MacroDeck.Sdk.Batteries;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Model.Resources;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;

namespace DeviceBatteryInfo;

public sealed partial class BatteryIntegration : IWidgetTypeProvider, IUiProvider
{
    private readonly Dictionary<string, string> _widgetTypeIds = new(StringComparer.Ordinal);

    string IWidgetTypeProvider.ProviderName => "Device Battery Info";

    public IReadOnlyList<WidgetTypeDescriptor> GetWidgetTypes() => BatteryWidgetTypes.All;

    async Task IWidgetTypeProvider.InitializeAsync(
        IWidgetTypeProviderContext context,
        CancellationToken cancellationToken
    )
    {
        foreach (var descriptor in BatteryWidgetTypes.All)
        {
            // A refusal here would leave the whole integration unusable, so it waits out the throttle.
            var registration = await HostCallRetry.RunAsync(
                () => context.RegisterWidgetTypeAsync(descriptor, cancellationToken),
                cancellationToken
            );
            _widgetTypeIds[descriptor.Id] = registration.WidgetTypeId;
            _logger.Information(
                "Registered widget type {LocalId} as {QualifiedId}.",
                descriptor.Id,
                registration.WidgetTypeId
            );
        }
    }

    public IReadOnlyList<UiSurfaceDeclaration> Surfaces { get; } =
        [
            new() { Kind = UiSurfaceKinds.Widget, SessionMode = UiSessionModes.Shared },
            new() { Kind = UiSurfaceKinds.Preview, SessionMode = UiSessionModes.Shared },
            new() { Kind = UiSurfaceKinds.Config, SessionMode = UiSessionModes.Exclusive },
        ];

    public Task<IUiSession?> CreateSessionAsync(
        UiSessionRequest request,
        CancellationToken cancellationToken
    )
    {
        var surface = request.Surface;
        _logger.Information(
            "UI session requested: kind={Kind} attrs=[{Attributes}]",
            surface.Kind,
            string.Join(", ", surface.Attributes.Select(a => $"{a.Key}={Preview(a.Value)}"))
        );

        IUiSession? session = surface.Kind switch
        {
            UiSurfaceKinds.Widget or UiSurfaceKinds.Preview => CreateWidgetSession(surface),
            UiSurfaceKinds.Config => CreateConfigSession(surface),
            _ => null,
        };

        _logger.Information(
            "UI session {Outcome} for kind={Kind}.",
            session is null ? "declined" : "created",
            surface.Kind
        );
        return Task.FromResult(session);
    }

    private static string Preview(JsonElement value)
    {
        var text = value.ToString();
        return text.Length <= 120 ? text : text[..120] + "...";
    }

    private UiViewSession? CreateWidgetSession(UiSurface surface)
    {
        var widgetType = Attribute(surface, UiWidgetSurfaceAttributes.WidgetType) ?? string.Empty;
        var localId = LocalWidgetId(widgetType);
        if (localId is null)
        {
            return null;
        }

        var cornerRadius = CornerRadius(surface);

        var isSample =
            AttributeJson(surface, UiWidgetSurfaceAttributes.Sample)
                is { ValueKind: JsonValueKind.True };
        if (isSample)
        {
            var demoState = new UiState<BatteryWidgetModel>(BatteryWidgetSamples.For(localId));
            return new UiViewSession(
                new UiView(surface, BatteryWidgetView.Build(localId, demoState, cornerRadius))
            );
        }

        var data = AttributeJson(surface, UiWidgetSurfaceAttributes.Data);
        var options = ParseOptions(data);
        IReadOnlyDictionary<Guid, UiResource>? icons = null;
        BatteryWidgetModel Compute() => BuildModel(options, icons);

        var initial = Compute();
        _logger.Information(
            "Opening {LocalId} widget with {RowCount} row(s), selected=[{Selected}].",
            localId,
            initial.Rows.Count,
            string.Join(", ", options.SourceIds)
        );

        var state = new UiState<BatteryWidgetModel>(initial);
        var view = new UiView(surface, BatteryWidgetView.Build(localId, state, cornerRadius));

        void Refresh() => state.Set(Compute());
        void OnRegistryChanged(object? sender, BatterySnapshotChangedEventArgs e) => Refresh();
        void OnCatalogChanged(object? sender, EventArgs e) => Refresh();
        _registry.Changed += OnRegistryChanged;
        _catalog.Changed += OnCatalogChanged;
        BatteryCatalogChanged += OnCatalogChanged;

        _polling.RequestRefresh();

        var closing = new CancellationTokenSource();
        if (options.Icons is { Count: > 0 })
        {
            _ = LoadIconsAsync();
        }

        async Task LoadIconsAsync()
        {
            try
            {
                var token = closing.Token;
                icons = await ResolveIconsAsync(options, token);
                if (!token.IsCancellationRequested)
                {
                    Refresh();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                _logger.Warning(exception, "Loading the icons of a battery widget failed.");
            }
        }

        return new UiViewSession(
            view,
            onDispose: () =>
            {
                closing.Cancel();
                closing.Dispose();
                _registry.Changed -= OnRegistryChanged;
                _catalog.Changed -= OnCatalogChanged;
                BatteryCatalogChanged -= OnCatalogChanged;
            }
        );
    }

    private UiViewSession? CreateConfigSession(UiSurface surface)
    {
        if (
            Attribute(surface, UiConfigSurfaceAttributes.EntryPoint)
            != UiConfigEntryPoints.WidgetConfig
        )
        {
            return null;
        }

        var widgetType = Attribute(surface, UiConfigSurfaceAttributes.WidgetType) ?? string.Empty;
        if (LocalWidgetId(widgetType) is not { } localId)
        {
            return null;
        }

        var data = AttributeJson(surface, UiConfigSurfaceAttributes.WidgetData);
        var options = ParseOptions(data);
        var view = new UiView(
            surface,
            BatteryWidgetConfigView.Build(localId, options, WidgetDevices(), data ?? default)
        );
        return new UiViewSession(view);
    }

    internal BatteryWidgetModel BuildModel(
        BatteryWidgetOptions options,
        IReadOnlyDictionary<Guid, UiResource>? icons = null
    )
    {
        var own = CurrentSlots();
        IReadOnlyList<BatteryWidgetRow> rows;
        if (options.SourceIds.Count == 0)
        {
            rows = own.Select(OwnRow).ToArray();
        }
        else
        {
            var ownById = own.ToDictionary(slot => slot.Id, StringComparer.Ordinal);
            var external = ExternalDevices().ToDictionary(d => d.Id, StringComparer.Ordinal);
            rows = options
                .SourceIds.Select(id =>
                    ownById.TryGetValue(id, out var slot) ? OwnRow(slot)
                    : external.TryGetValue(id, out var device) ? ExternalRow(device)
                    : null
                )
                .OfType<BatteryWidgetRow>()
                .ToArray();
        }

        if (icons is { Count: > 0 })
        {
            rows = rows.Select(row =>
                    options.IconFor(row.Id) is { } id && icons.TryGetValue(id, out var icon)
                        ? row with { Icon = icon }
                        : row
                )
                .ToArray();
        }

        return new BatteryWidgetModel(options.Order(rows), options);
    }

    // Per session: a replaced icon keeps its id but gets a new hash.
    internal async Task<IReadOnlyDictionary<Guid, UiResource>> ResolveIconsAsync(
        BatteryWidgetOptions options,
        CancellationToken cancellationToken
    )
    {
        var resolved = new Dictionary<Guid, UiResource>();
        if (_context?.UiResources is not { } resources || options.Icons is not { Count: > 0 } icons)
        {
            return resolved;
        }

        foreach (var id in icons.Values.Distinct())
        {
            try
            {
                resolved[id] = await HostCallRetry.RunAsync(
                    () => resources.GetIconAsync(id, cancellationToken),
                    cancellationToken
                );
            }
            catch (UiResourceException exception)
            {
                _logger.Warning(
                    "Could not load icon {IconId} for a battery widget ({ErrorCode}).",
                    id,
                    exception.ErrorCode
                );
            }
        }

        return resolved;
    }

    private BatteryWidgetRow OwnRow(BatterySlot slot)
    {
        if (_registry.TryGet(slot.Id, out var snapshot))
        {
            var reading = snapshot.Reading;
            return new BatteryWidgetRow(
                slot.Id,
                slot.DisplayName,
                reading.Percent,
                reading.Status,
                reading.IsCharging,
                snapshot.IsStale,
                FormatTimeToFull(reading.TimeToFull),
                BatteryTrendFormatter.FormatText(_trend.GetTrend(snapshot)),
                slot.Kind
            );
        }

        return new BatteryWidgetRow(
            slot.Id,
            slot.DisplayName,
            null,
            BatteryStatus.Unknown,
            false,
            true,
            null,
            Kind: slot.Kind
        );
    }

    private static BatteryWidgetRow ExternalRow(BatteryDeviceSnapshot device)
    {
        var status = ExternalBatteryDevices.StatusOf(device.ChargeState, device.LevelPercent);
        return new BatteryWidgetRow(
            ExternalBatteryDevices.RowKey(device.Id),
            device.Name,
            device.LevelPercent,
            status,
            status is BatteryStatus.Charging,
            !device.IsConnected,
            FormatTimeToFull(device.TimeToFull),
            Kind: ExternalBatteryDevices.KindOf(device.Kind)
        );
    }

    internal WidgetDevice[] WidgetDevices() =>
        [
            .. CurrentSlots()
                .Select(slot => new WidgetDevice(slot.Id, slot.Id, slot.DisplayName, IsOwn: true)),
            .. ExternalDevices()
                .Select(device => new WidgetDevice(
                    device.Id,
                    ExternalBatteryDevices.RowKey(device.Id),
                    Strings.Widgets.Config.Devices.External(device.Name, device.ProviderName),
                    IsOwn: false
                )),
        ];

    private string? LocalWidgetId(string widgetTypeAttribute)
    {
        foreach (var (localId, qualifiedId) in _widgetTypeIds)
        {
            if (string.Equals(widgetTypeAttribute, qualifiedId, StringComparison.Ordinal))
            {
                return localId;
            }
        }

        if (BatteryWidgetTypes.Matches(widgetTypeAttribute, BatteryWidgetTypes.PanelId))
        {
            return BatteryWidgetTypes.PanelId;
        }

        return BatteryWidgetTypes.Matches(widgetTypeAttribute, BatteryWidgetTypes.TileId)
            ? BatteryWidgetTypes.TileId
            : null;
    }

    internal static BatteryWidgetOptions ParseOptions(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } obj)
        {
            return BatteryWidgetOptions.Default;
        }

        var sourceIds =
            obj.TryGetProperty("sourceIds", out var ids) && ids.ValueKind == JsonValueKind.Array
                ? ids.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .ToArray()
                : [];

        bool Flag(string key, bool fallback) =>
            obj.TryGetProperty(key, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : fallback;

        var low =
            obj.TryGetProperty("lowThreshold", out var threshold)
            && threshold.ValueKind == JsonValueKind.Number
            && threshold.TryGetInt32(out var parsed)
                ? Math.Clamp(parsed, 1, 99)
                : BatteryWidgetOptions.Default.LowThreshold;

        var sort =
            obj.TryGetProperty("sort", out var sortValue)
            && sortValue.ValueKind == JsonValueKind.String
                ? BatteryWidgetOptions.ParseSort(sortValue.GetString())
                : BatterySortMode.Manual;

        var title =
            obj.TryGetProperty("title", out var titleValue)
            && titleValue.ValueKind == JsonValueKind.String
                ? titleValue.GetString() ?? string.Empty
                : string.Empty;

        var layout =
            obj.TryGetProperty("layout", out var layoutValue)
            && layoutValue.ValueKind == JsonValueKind.String
                ? BatteryWidgetOptions.ParseLayout(layoutValue.GetString())
                : BatteryWidgetLayout.Rings;

        var colors =
            obj.TryGetProperty("colors", out var colorsValue)
            && colorsValue.ValueKind == JsonValueKind.String
                ? BatteryWidgetOptions.ParseColors(colorsValue.GetString())
                : BatteryWidgetOptions.Default.Colors;

        var listAlign =
            obj.TryGetProperty("listAlign", out var listAlignValue)
            && listAlignValue.ValueKind == JsonValueKind.String
                ? BatteryWidgetOptions.ParseListAlign(listAlignValue.GetString())
                : BatteryWidgetOptions.Default.ListAlign;

        var ringSize =
            obj.TryGetProperty("ringSize", out var ringSizeValue)
            && ringSizeValue.ValueKind == JsonValueKind.Number
            && ringSizeValue.TryGetInt32(out var parsedRingSize)
                ? Math.Clamp(
                    parsedRingSize,
                    BatteryWidgetOptions.MinRingSize,
                    BatteryWidgetOptions.MaxRingSize
                )
                : BatteryWidgetOptions.MaxRingSize;

        var namePosition =
            obj.TryGetProperty("namePosition", out var namePositionValue)
            && namePositionValue.ValueKind == JsonValueKind.String
                ? BatteryWidgetOptions.ParseNamePosition(namePositionValue.GetString())
                : BatteryNamePosition.Below;

        var ringStyle =
            obj.TryGetProperty("ringStyle", out var ringStyleValue)
            && ringStyleValue.ValueKind == JsonValueKind.String
                ? BatteryWidgetOptions.ParseRingStyle(ringStyleValue.GetString())
                : BatteryRingStyle.Ring;

        // Macro Deck's Set Accent Color action writes accentColor; ringColor is what older widgets stored.
        var ringColor =
            HexColor(obj, "accentColor") ?? HexColor(obj, "ringColor") ?? BatteryWidgetRow.White;

        var thresholds =
            obj.TryGetProperty("thresholds", out var thresholdsValue)
            && UiThresholds.TryParse(thresholdsValue, out var parsedThresholds)
                ? parsedThresholds
                : null;

        var icons = obj.TryGetProperty("icons", out var iconsValue)
            ? BatteryWidgetOptions.ParseIcons(iconsValue)
            : null;

        var appearance = UiWidgetAppearance.Read(obj);

        return new BatteryWidgetOptions(
            sourceIds,
            Flag("showBar", true),
            Flag("showPercent", true),
            Flag("showCharging", true),
            Flag("showTimeToFull", true),
            Flag("showTrend", true),
            low,
            sort,
            title,
            layout,
            Flag("showNames", false),
            colors,
            listAlign,
            Flag("showRingTrend", false),
            NonEmpty(appearance.BackgroundColor),
            NonEmpty(appearance.LabelColor),
            ringSize,
            namePosition,
            ringColor,
            Flag("lowInRed", true),
            thresholds,
            icons,
            HexColor(obj, "iconColor"),
            ringStyle
        );
    }

    private static string? HexColor(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String
        && BatteryWidgetRow.IsHexColor(value.GetString())
            ? value.GetString()!.ToUpperInvariant()
            : null;

    private static string? NonEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Attribute(UiSurface surface, string key) =>
        surface.Attributes.TryGetValue(key, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonElement? AttributeJson(UiSurface surface, string key) =>
        surface.Attributes.TryGetValue(key, out var value) ? value : null;

    private static int CornerRadius(UiSurface surface) =>
        surface.Attributes.TryGetValue(UiWidgetSurfaceAttributes.CornerRadius, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var radius)
            ? radius
            : 16;

    private static string? FormatTimeToFull(TimeSpan? value) =>
        value is { } span && span > TimeSpan.Zero
            ? $"{(int)span.TotalHours}:{span.Minutes:D2}"
            : null;
}
