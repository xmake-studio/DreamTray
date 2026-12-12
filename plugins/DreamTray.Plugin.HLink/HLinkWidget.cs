using System.Windows;
using System.Windows.Controls;

namespace DreamTray.Plugins.HLink;

internal sealed class HLinkWidgetFactory(HLinkPlugin plugin) : IWidgetFactory
{
    public string TypeId => "hlink.devices";
    public string DisplayName => "Умный дом (HLink)";
    public string Description => "Свет, подсветка, датчики и другие устройства HLink в локальной сети.";
    public string Glyph => "";
    public bool AllowMultiple => true;

    public IWidget Create(IWidgetContext context) => new HLinkWidget(plugin, context);
}

/// <summary>
/// One device, or every device, on the main panel. Live only while the panel is
/// open: becoming visible takes an interest handle (subscribe to everything),
/// hiding releases it.
/// </summary>
internal sealed class HLinkWidget : IWidget
{
    private readonly HLinkPlugin _plugin;
    private readonly IWidgetContext _context;
    private readonly StackPanel _root = new();
    private readonly TextBlock _accessoryText = PluginUi.Caption("");
    /// <summary>Holds a single-device widget's main switch, next to the status text.</summary>
    private readonly Border _switchSlot = new() { Margin = new Thickness(8, 0, 0, 0) };
    private readonly StackPanel _accessory = new() { Orientation = Orientation.Horizontal };
    private DeviceView? _single;
    private readonly Dictionary<string, DeviceView> _views = new(StringComparer.Ordinal);
    private IDisposable? _interest;
    private bool _visible, _dirty = true;
    private string _deviceId;

    public HLinkWidget(HLinkPlugin plugin, IWidgetContext context)
    {
        _plugin = plugin;
        _context = context;
        _deviceId = context.Storage.Get("device", "");
        _accessoryText.TextWrapping = TextWrapping.NoWrap;
        _accessoryText.VerticalAlignment = VerticalAlignment.Center;
        _accessory.Children.Add(_accessoryText);
        _accessory.Children.Add(_switchSlot);
        Client.DeviceChanged += OnDeviceChanged;
        Client.ValuesChanged += OnValuesChanged;
        Rebuild();
    }

    private HLinkClient Client => _plugin.Client;

    public string Title => _deviceId.Length > 0 ? Client.Find(_deviceId)?.DisplayName ?? _deviceId : "Умный дом";
    public FrameworkElement View => _root;
    public FrameworkElement? HeaderAccessory => _accessory;

    public void OnVisibilityChanged(bool visible)
    {
        _visible = visible;
        if (visible)
        {
            _interest ??= Client.AcquireInterest();
            if (_dirty) Rebuild();
        }
        else
        {
            _interest?.Dispose();
            _interest = null;
        }
    }

    public FrameworkElement? CreateSettingsView()
    {
        var devices = Client.Devices.Where(d => d.Compatible && d.HasControls).ToList();
        var items = new List<string> { "Все устройства" };
        items.AddRange(devices.Select(d => $"{d.DisplayName} ({d.Id})"));
        int selected = Math.Max(0, devices.FindIndex(d => d.Id == _deviceId) + 1);
        var combo = PluginUi.IndexCombo(items, selected, i =>
        {
            _deviceId = i == 0 ? "" : devices[i - 1].Id;
            _context.Storage.Set("device", _deviceId);
            _context.RequestTitleUpdate();
            Rebuild();
        });
        return PluginUi.Stack(
            PluginUi.LabelRow("Показывать", combo, 0),
            PluginUi.Caption("Имена, комнаты и правила настраиваются в Настройки → Плагины → HLink."));
    }

    private void OnDeviceChanged(HDevice d)
    {
        if (_deviceId.Length > 0 && d.Id != _deviceId) return;
        if (_deviceId == d.Id) _context.RequestTitleUpdate();
        // Presence changes are cheap to apply in place; anything else (new device,
        // new schema, rename) rebuilds.
        if (_views.TryGetValue(d.Id, out var v) && _built.TryGetValue(d.Id, out var b) &&
            ReferenceEquals(b.Schema, d.Schema) && b.Name == d.DisplayName)
        {
            v.UpdatePresence();
            UpdateAccessory();
            UpdateBody();
            return;
        }
        _dirty = true;
        if (_visible) Rebuild();
    }

    /// <summary>What each view was built from, to tell a presence change from a rebuild.</summary>
    private readonly Dictionary<string, (HSchema? Schema, string Name)> _built = new(StringComparer.Ordinal);

    private void OnValuesChanged(HDevice d, IReadOnlyList<string> paths)
    {
        if (_views.TryGetValue(d.Id, out var v)) v.Refresh(paths);
    }

    private void Rebuild()
    {
        _dirty = false;
        _root.Children.Clear();
        _views.Clear();
        _built.Clear();
        _single = null;
        _switchSlot.Child = null;
        _root.Visibility = Visibility.Visible;

        if (!Client.Running)
        {
            _root.Children.Add(PluginUi.Caption("Плагин HLink выключен."));
            return;
        }

        var devices = _deviceId.Length > 0
            ? Client.Find(_deviceId) is { } one ? [one] : new List<HDevice>()
            : Client.Devices.Where(d => d.Compatible && d.HasControls).ToList();

        if (devices.Count == 0)
        {
            _root.Children.Add(PluginUi.Caption(_deviceId.Length > 0
                ? "Устройство пока не найдено в сети."
                : "Устройства HLink не найдены. ПК и устройства должны быть в одной локальной сети."));
            UpdateAccessory();
            return;
        }

        bool many = devices.Count > 1 || _deviceId.Length == 0;
        foreach (var d in devices)
        {
            var view = new DeviceView(Client, d, showHeader: many);
            if (_root.Children.Count > 0) view.Element.Margin = new Thickness(0, 14, 0, 0);
            if (!many)
            {
                _single = view;
                _switchSlot.Child = view.HeaderSwitch;
                view.StatusChanged += UpdateAccessory;
                view.LayoutChanged += UpdateBody;
            }
            _root.Children.Add(view.Element);
            _views[d.Id] = view;
            _built[d.Id] = (d.Schema, d.DisplayName);
        }
        UpdateAccessory();
        UpdateBody();
    }

    /// <summary>
    /// A single device whose rows are all hidden (switched off, switch in the
    /// title) collapses the body, so the card shrinks to its title row.
    /// </summary>
    private void UpdateBody() =>
        _root.Visibility = _single is { Element.Visibility: Visibility.Collapsed } ? Visibility.Collapsed : Visibility.Visible;

    private void UpdateAccessory()
    {
        _switchSlot.Visibility = _switchSlot.Child != null ? Visibility.Visible : Visibility.Collapsed;
        if (_deviceId.Length > 0)
        {
            var d = Client.Find(_deviceId);
            _accessoryText.Text = d == null ? ""
                : _single is { StatusText.Length: > 0 } s ? s.StatusText
                : d.Online ? d.Room : "нет связи";
            return;
        }
        var all = Client.Devices;
        int online = all.Count(d => d.Online);
        _accessoryText.Text = all.Count == 0 ? "" : $"{online} из {all.Count} в сети";
    }

    public void Dispose()
    {
        Client.DeviceChanged -= OnDeviceChanged;
        Client.ValuesChanged -= OnValuesChanged;
        _interest?.Dispose();
        _interest = null;
    }
}
