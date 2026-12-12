using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// An editor for one property value, shaped by the property's schema: a switch
/// for bool, a list for enum, a slider for a ranged number, a hue slider for a
/// colour, a text box otherwise.
/// </summary>
internal sealed class ValueEditor
{
    private readonly Func<object?> _get;
    public FrameworkElement Element { get; }
    public object? Value => _get();

    private ValueEditor(FrameworkElement e, Func<object?> get) { Element = e; _get = get; }

    public static ValueEditor For(HPropInfo? p, object? initial)
    {
        if (p == null) return Text(initial?.ToString() ?? "", s => s);
        switch (p.Type)
        {
            case "bool":
            {
                var sw = PluginUi.Switch(HValue.AsBool(initial), _ => { });
                return new ValueEditor(sw, () => sw.IsChecked == true);
            }
            case "enum":
            {
                int idx = initial is long l ? (int)l : 0;
                var combo = PluginUi.IndexCombo(p.Values, Math.Clamp(idx, 0, Math.Max(0, p.Values.Length - 1)), _ => { });
                return new ValueEditor(combo, () => (long)Math.Max(0, combo.SelectedIndex));
            }
            case "int" or "float" when p.Min != null && p.Max != null:
            {
                bool isInt = p.Type == "int";
                var readout = PluginUi.Value("");
                readout.MinWidth = 44;
                readout.Margin = new Thickness(10, 0, 0, 0);
                readout.TextAlignment = TextAlignment.Right;
                double start = initial == null ? p.Min.Value : HValue.AsDouble(initial);
                var slider = PluginUi.Slider(p.Min.Value, p.Max.Value, start,
                    v => readout.Text = p.Format(isInt ? (long)Math.Round(v) : v));
                slider.IsSnapToTickEnabled = true;
                slider.TickFrequency = p.Step ?? (isInt ? 1 : 0.1);
                readout.Text = p.Format(isInt ? (long)Math.Round(slider.Value) : slider.Value);
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(slider);
                row.Children.Add(readout);
                return new ValueEditor(row, () => isInt ? (long)Math.Round(slider.Value) : Math.Round(slider.Value, p.Decimals ?? 2));
            }
            case "int":
                return Text(initial?.ToString() ?? "0", s => long.TryParse(s, out var v) ? v : 0L);
            case "float":
                return Text(Convert.ToString(initial ?? 0.0, CultureInfo.CurrentCulture) ?? "0",
                    s => double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) ? v : 0.0);
            case "color":
            {
                var c0 = initial is long rgb ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : Colors.White;
                var swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Margin = new Thickness(10, 0, 0, 0), Background = new SolidColorBrush(c0) };
                var slider = PluginUi.Slider(0, 359, DeviceView.HueOf(c0), h => swatch.Background = new SolidColorBrush(DeviceView.Hue(h)));
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(slider);
                row.Children.Add(swatch);
                return new ValueEditor(row, () =>
                {
                    var c = DeviceView.Hue(slider.Value);
                    return (long)((c.R << 16) | (c.G << 8) | c.B);
                });
            }
            default:
                return Text(initial?.ToString() ?? "", s => s);
        }
    }

    private static ValueEditor Text(string initial, Func<string, object?> parse)
    {
        var box = PluginUi.TextBox(initial, 140);
        return new ValueEditor(box, () => parse(box.Text.Trim()));
    }
}

/// <summary>Two combos: device, then one of its properties.</summary>
internal sealed class PropPicker
{
    private readonly List<HDevice> _devices;
    private readonly ComboBox _dev;
    private readonly ComboBox _prop;
    private List<HPropInfo> _props = [];

    public FrameworkElement Element { get; }
    public event Action? Changed;

    public HDevice? Device => _dev.SelectedIndex >= 0 ? _devices[_dev.SelectedIndex] : null;
    public HPropInfo? Prop => _prop.SelectedIndex >= 0 && _prop.SelectedIndex < _props.Count ? _props[_prop.SelectedIndex] : null;

    /// <param name="filter">Which properties to offer.</param>
    public PropPicker(HLinkClient client, Func<HNodeInfo, HPropInfo, bool> filter, string? dev = null, string? path = null)
    {
        _devices = client.Devices.Where(d => d.Schema != null && d.Compatible).ToList();
        int devIdx = dev == null ? (_devices.Count > 0 ? 0 : -1) : _devices.FindIndex(d => d.Id == dev);
        _dev = PluginUi.IndexCombo(_devices.Select(d => d.DisplayName), devIdx, _ =>
        {
            FillProps(filter, null);
            Changed?.Invoke();
        });
        _prop = PluginUi.IndexCombo([], -1, _ => Changed?.Invoke());
        _prop.MinWidth = 200;
        _prop.MaxWidth = 260;
        FillProps(filter, path);

        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(_dev);
        _prop.Margin = new Thickness(8, 0, 0, 0);
        panel.Children.Add(_prop);
        Element = panel;
    }

    private void FillProps(Func<HNodeInfo, HPropInfo, bool> filter, string? select)
    {
        _props = [];
        _prop.Items.Clear();
        var d = Device;
        if (d?.Schema == null) return;
        foreach (var n in d.Schema.Nodes)
            foreach (var p in n.Props)
            {
                if (!filter(n, p)) continue;
                _props.Add(p);
                bool main = p.Role == "power" || n.Props.Count == 1;
                _prop.Items.Add(main ? n.Name : $"{n.Name} · {p.Label}");
            }
        _prop.SelectedIndex = select == null ? (_props.Count > 0 ? 0 : -1) : _props.FindIndex(p => p.Path == select);
    }

    /// <summary>Anything a scene or an action may write.</summary>
    public static bool Writable(HNodeInfo n, HPropInfo p) => p.Writable && p.Type != "action" && n.Kind != "scenes";

    /// <summary>Anything a trigger or a condition may watch.</summary>
    public static bool Readable(HNodeInfo n, HPropInfo p) => p.Type != "action";
}

internal static class Dialogs
{
    public static Window Make(FrameworkElement owner, string title, double width, double height)
    {
        var w = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(owner),
            ShowInTaskbar = false,
        };
        w.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
        return w;
    }

    public static TextBlock Section(string text, double top = 16)
    {
        var t = new TextBlock { Text = text, Style = PluginUi.Style("BodyText"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, top, 0, 4) };
        return t;
    }

    /// <summary>Content area that scrolls, with a fixed button bar under it.</summary>
    public static Grid Layout(UIElement body, UIElement buttons)
    {
        var grid = new Grid { Margin = new Thickness(18, 14, 18, 14) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (PluginUi.Style("ThinScrollViewer") is { } st) scroll.Style = st;
        Grid.SetRow(scroll, 0);
        Grid.SetRow(buttons, 1);
        grid.Children.Add(scroll);
        grid.Children.Add(buttons);
        return grid;
    }

    public static StackPanel ButtonBar(params FrameworkElement[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var b in buttons)
        {
            b.Margin = new Thickness(8, 0, 0, 0);
            bar.Children.Add(b);
        }
        return bar;
    }

    public static Button Small(string text, Action onClick)
    {
        var b = PluginUi.Button(text, onClick);
        b.Padding = new Thickness(8, 2, 8, 2);
        return b;
    }
}
