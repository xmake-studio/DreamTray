using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// Controls for one device, generated from its schema: a switch per power
/// property, a combo per enum, a slider per ranged number, a readout for anything
/// read-only. Nothing here knows about particular devices — a new firmware with new
/// properties shows up correctly without a DreamTray update.
/// </summary>
internal sealed class DeviceView
{
    private const double NodeGap = 8, RowGap = 4, Indent = 12;

    private readonly HLinkClient _client;
    private readonly HDevice _dev;
    private readonly Dictionary<string, Action<object?>> _updaters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Slider> _sliders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _localEdit = new(StringComparer.Ordinal);
    /// <summary>Per power property: the rows that only make sense while it is on.</summary>
    private readonly Dictionary<string, List<UIElement>> _dependents = new(StringComparer.Ordinal);
    /// <summary>The top margin each body child asked for, re-applied as rows hide and show.</summary>
    private readonly Dictionary<FrameworkElement, Thickness> _margins = [];
    private readonly StackPanel _body = new();
    private readonly TextBlock _status = PluginUi.Caption("");
    private readonly bool _showHeader;
    private bool _updating;

    public FrameworkElement Element { get; }
    public HDevice Device => _dev;

    /// <summary>
    /// The device's one main switch, when it has exactly one: it rides on the title
    /// row instead of repeating the device's name as a row of its own. Null when
    /// the device has several switches (or none).
    /// </summary>
    public FrameworkElement? HeaderSwitch { get; }

    /// <summary>Error / presence text, for a host that shows it in its own title row.</summary>
    public string StatusText => _status.Text;
    public event Action? StatusChanged;
    /// <summary>Raised when the view collapses (nothing to show) or comes back.</summary>
    public event Action? LayoutChanged;

    public DeviceView(HLinkClient client, HDevice dev, bool showHeader)
    {
        _client = client;
        _dev = dev;
        _showHeader = showHeader;
        _status.HorizontalAlignment = HorizontalAlignment.Right;
        _status.TextWrapping = TextWrapping.NoWrap;
        _status.Visibility = Visibility.Collapsed;

        HNodeInfo? promoted = null;
        if (!dev.Compatible)
            Add(PluginUi.Caption($"Версия протокола v{dev.Version} не поддерживается этим плагином."));
        else if (dev.Schema == null)
            Add(PluginUi.Caption("Загрузка описания устройства…"));
        else
        {
            var nodes = dev.Schema.Nodes;
            promoted = Promoted(nodes);
            if (promoted != null)
            {
                HeaderSwitch = Control(promoted, promoted.Power!);
                HeaderSwitch.ToolTip = promoted.Name;
            }

            for (int i = 0; i < nodes.Count;)
            {
                // A run of bare on/off nodes (lamp 1, lamp 2, …) packs two to a row.
                int j = i;
                while (j < nodes.Count && IsBareSwitch(nodes[j]) && nodes[j] != promoted) j++;
                if (j - i >= 3)
                {
                    AddSwitchGrid(nodes.Skip(i).Take(j - i).ToList());
                    i = j;
                    continue;
                }
                AddNode(nodes[i], nodes[i] == promoted);
                i++;
            }
        }

        if (showHeader)
        {
            var title = new TextBlock
            {
                Text = dev.DisplayName,
                Style = PluginUi.Style("BodyText"),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(_status);
            if (HeaderSwitch != null)
            {
                HeaderSwitch.Margin = new Thickness(8, 0, 0, 0);
                right.Children.Add(HeaderSwitch);
            }
            var stack = new StackPanel();
            stack.Children.Add(PluginUi.Row(title, right));
            _body.Margin = new Thickness(0, 6, 0, 0);
            stack.Children.Add(_body);
            Element = stack;
        }
        else
        {
            Element = _body;
        }

        UpdatePresence();
        Refresh(null);
        Relayout();
    }

    public void UpdatePresence()
    {
        double opacity = _dev.Online ? 1.0 : 0.55;
        Element.Opacity = opacity;
        if (HeaderSwitch != null && !_showHeader) HeaderSwitch.Opacity = opacity;
        if (!_dev.Online) SetStatus("нет связи");
        else if (_status.Text == "нет связи") SetStatus("");
    }

    /// <summary>Re-reads values (all of them when paths is null).</summary>
    public void Refresh(IEnumerable<string>? paths)
    {
        _updating = true;
        try
        {
            foreach (var path in paths ?? _updaters.Keys.ToList())
                if (_updaters.TryGetValue(path, out var u)) u(_dev.Get(path));
        }
        finally { _updating = false; }
    }

    private void SetStatus(string text)
    {
        if (_status.Text == text) return;
        _status.Text = text;
        _status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusChanged?.Invoke();
    }

    // ------------------------------------------------------------------ layout

    /// <summary>
    /// The node whose switch can stand for the whole device: the only node with a
    /// power switch, and the first one, so it is what the device "is".
    /// </summary>
    private static HNodeInfo? Promoted(List<HNodeInfo> nodes)
    {
        var powered = nodes.Where(n => n.Power != null).Take(2).ToList();
        return powered.Count == 1 && powered[0] == nodes[0] ? powered[0] : null;
    }

    private static bool IsBareSwitch(HNodeInfo n) => n.Power != null && n.Props.Count == 1;

    private void Add(FrameworkElement e, double top = NodeGap, double left = 0)
    {
        _margins[e] = new Thickness(left, top, 0, 0);
        e.Margin = _margins[e];
        _body.Children.Add(e);
    }

    /// <summary>
    /// The first visible row sits flush under the title whatever gap it asked for,
    /// and a body with nothing visible collapses so the card does not keep an
    /// empty strip (a switched-off device whose switch is in the header).
    /// </summary>
    private void Relayout()
    {
        bool first = true;
        foreach (UIElement child in _body.Children)
        {
            if (child.Visibility != Visibility.Visible || child is not FrameworkElement fe) continue;
            var m = _margins.GetValueOrDefault(fe, fe.Margin);
            fe.Margin = first ? new Thickness(m.Left, 0, m.Right, m.Bottom) : m;
            first = false;
        }
        // With a header the device stays (its name and switch); without one the
        // whole element goes, and the widget collapses its card body.
        _body.Visibility = first ? Visibility.Collapsed : Visibility.Visible;
        LayoutChanged?.Invoke();
    }

    private void AddSwitchGrid(List<HNodeInfo> nodes)
    {
        var grid = new UniformGrid { Columns = 2 };
        for (int k = 0; k < nodes.Count; k++)
        {
            var label = PluginUi.Body(nodes[k].Name);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.ToolTip = nodes[k].Name;
            var cell = PluginUi.Row(label, Control(nodes[k], nodes[k].Power!));
            cell.Margin = new Thickness(0, k >= 2 ? 6 : 0, k % 2 == 0 ? 16 : 0, 0);
            grid.Children.Add(cell);
        }
        Add(grid);
    }

    private void AddNode(HNodeInfo node, bool promoted)
    {
        var power = node.Power;
        var rest = node.Props.Where(p => p != power).ToList();

        if (promoted)
        {
            // The switch is in the title row; the rest are only shown while it is on.
            if (Details(node, rest) is { } details)
            {
                Add(details);
                Depend(power!, details);
            }
            return;
        }

        if (power != null)
        {
            Add(PluginUi.LabelRow(node.Name, Control(node, power)));
            if (Details(node, rest) is { } details)
            {
                Add(details, RowGap, Indent);
                Depend(power, details);
            }
            return;
        }

        if (rest.Count == 1)
        {
            Add(PluginUi.LabelRow(node.Name, Control(node, rest[0])));
            return;
        }

        if (rest.Count is > 1 and <= 3 && rest.All(p => !p.Writable))
        {
            Add(PluginUi.Row(PluginUi.Body(node.Name), Summary(rest)));
            return;
        }

        if (rest.Count == 0) return;
        Add(PluginUi.Caption(node.Name));
        Add(Details(node, rest)!, 2);
    }

    /// <summary>
    /// A node's secondary properties: a row each, then its actions (scenes,
    /// "run" buttons) as one wrapping line of buttons named after the action.
    /// </summary>
    private StackPanel? Details(HNodeInfo node, List<HPropInfo> props)
    {
        if (props.Count == 0) return null;
        var panel = new StackPanel();
        foreach (var p in props.Where(p => !IsAction(p)))
            panel.Children.Add(PluginUi.LabelRow(p.Label, Control(node, p), panel.Children.Count > 0 ? RowGap : 0));

        var actions = props.Where(IsAction).ToList();
        if (actions.Count > 0)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, panel.Children.Count > 0 ? 6 : 0, 0, -6) };
            foreach (var a in actions)
            {
                var b = PluginUi.Button(a.Label, () => Send(a, true));
                b.Padding = new Thickness(10, 3, 10, 3);
                b.Margin = new Thickness(0, 0, 6, 6);
                wrap.Children.Add(b);
            }
            panel.Children.Add(wrap);
        }
        return panel;
    }

    private static bool IsAction(HPropInfo p) => p.Writable && p.Type == "action";

    /// <summary>A few read-only values on one line ("23,9 °C · ok"), labels in the tooltip.</summary>
    private TextBlock Summary(List<HPropInfo> props)
    {
        var t = PluginUi.Value("—");
        t.TextTrimming = TextTrimming.CharacterEllipsis;
        void Update()
        {
            var values = props.Select(p => p.Format(_dev.Get(p.Path))).ToList();
            t.Text = string.Join(" · ", values);
            t.ToolTip = string.Join("\n", props.Select((p, i) => $"{p.Label}: {values[i]}"));
        }
        foreach (var p in props) _updaters[p.Path] = _ => Update();
        return t;
    }

    private void Depend(HPropInfo power, UIElement e)
    {
        if (!_dependents.TryGetValue(power.Path, out var list)) _dependents[power.Path] = list = [];
        list.Add(e);
    }

    private void ShowDependents(HPropInfo p, bool on)
    {
        if (!_dependents.TryGetValue(p.Path, out var list)) return;
        var v = on ? Visibility.Visible : Visibility.Collapsed;
        bool changed = false;
        foreach (var e in list)
        {
            if (e.Visibility == v) continue;
            e.Visibility = v;
            changed = true;
        }
        if (changed) Relayout();
    }

    private FrameworkElement Control(HNodeInfo node, HPropInfo p)
    {
        if (!p.Writable) return ReadOnly(p);
        return p.Type switch
        {
            "bool" => BoolControl(p),
            "enum" => EnumControl(node, p),
            "int" or "float" when p.Min != null && p.Max != null => SliderControl(node, p),
            "color" => ColorControl(p),
            "action" => ActionControl(p),
            "string" => StringControl(p),
            _ => ReadOnly(p),
        };
    }

    private FrameworkElement ReadOnly(HPropInfo p)
    {
        var t = PluginUi.Value("—");
        _updaters[p.Path] = v => t.Text = p.Format(v);
        return t;
    }

    private FrameworkElement BoolControl(HPropInfo p)
    {
        var sw = PluginUi.Switch(false, on =>
        {
            ShowDependents(p, on);
            if (!_updating) Send(p, on);
        });
        _updaters[p.Path] = v =>
        {
            bool on = HValue.AsBool(v);
            sw.IsChecked = on;
            ShowDependents(p, on);
        };
        return sw;
    }

    private FrameworkElement EnumControl(HNodeInfo node, HPropInfo p)
    {
        var combo = PluginUi.IndexCombo(p.Values, -1, i =>
        {
            if (_updating) return;
            ApplyPer(node, p, i);
            Send(p, (long)i);
        });
        _updaters[p.Path] = v =>
        {
            int i = v is long l ? (int)l : -1;
            if (combo.IsDropDownOpen) return;
            combo.SelectedIndex = i >= 0 && i < p.Values.Length ? i : -1;
            ApplyPer(node, p, i);
        };
        return combo;
    }

    private void ApplyPer(HNodeInfo node, HPropInfo p, int index)
    {
        if (p.Per == null || index < 0 || index >= p.Per.Count) return;
        bool was = _updating;
        _updating = true;          // range coercion must not echo back as a write
        try
        {
            foreach (var (sibling, range) in p.Per[index])
            {
                if (!_sliders.TryGetValue(node.Id + "/" + sibling, out var s)) continue;
                s.Minimum = range.Min;
                s.Maximum = range.Max;
            }
        }
        finally { _updating = was; }
    }

    private FrameworkElement SliderControl(HNodeInfo node, HPropInfo p)
    {
        bool isInt = p.Type == "int";
        var readout = PluginUi.Value("");
        readout.MinWidth = 34;
        readout.Margin = new Thickness(8, 0, 0, 0);
        readout.TextAlignment = TextAlignment.Right;
        double? pending = null;
        var throttle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        throttle.Tick += (_, _) =>
        {
            throttle.Stop();
            if (pending is double v) Send(p, isInt ? (long)Math.Round(v) : Math.Round(v, p.Decimals ?? 2));
            pending = null;
        };

        var slider = PluginUi.Slider(p.Min!.Value, p.Max!.Value, p.Min.Value, v =>
        {
            readout.Text = p.Format(isInt ? (long)Math.Round(v) : v);
            if (_updating) return;
            _localEdit[p.Path] = DateTime.UtcNow;
            pending = v;
            if (!throttle.IsEnabled) throttle.Start();
        });
        slider.IsSnapToTickEnabled = isInt || p.Step != null;
        slider.TickFrequency = p.Step ?? (isInt ? 1 : 0.1);
        _sliders[p.Path] = slider;

        _updaters[p.Path] = v =>
        {
            readout.Text = p.Format(v);
            bool editing = slider.IsMouseCaptureWithin || slider.IsKeyboardFocusWithin && pending != null;
            bool recent = _localEdit.TryGetValue(p.Path, out var at) && DateTime.UtcNow - at < TimeSpan.FromMilliseconds(800);
            if (v != null && !editing && !recent) slider.Value = HValue.AsDouble(v);
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(slider);
        row.Children.Add(readout);
        return row;
    }

    private FrameworkElement ColorControl(HPropInfo p)
    {
        var swatch = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Margin = new Thickness(10, 0, 0, 0) };
        var slider = PluginUi.Slider(0, 359, 0, h =>
        {
            swatch.Background = new SolidColorBrush(Hue(h));
            if (_updating) return;
            var c = Hue(h);
            _localEdit[p.Path] = DateTime.UtcNow;
            Send(p, (long)((c.R << 16) | (c.G << 8) | c.B));
        });
        slider.Width = 122;
        _updaters[p.Path] = v =>
        {
            if (v is not long rgb) return;
            var c = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            swatch.Background = new SolidColorBrush(c);
            if (!slider.IsMouseCaptureWithin) slider.Value = HueOf(c);
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(slider);
        row.Children.Add(swatch);
        return row;
    }

    private FrameworkElement ActionControl(HPropInfo p)
    {
        var b = PluginUi.Button(p.Role == "scene" ? "Применить" : "Выполнить", () => Send(p, true));
        b.Padding = new Thickness(10, 3, 10, 3);
        return b;
    }

    private FrameworkElement StringControl(HPropInfo p)
    {
        var box = PluginUi.TextBox("", 150);
        void Commit() { if (!_updating) Send(p, box.Text); }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        box.LostKeyboardFocus += (_, _) => Commit();
        _updaters[p.Path] = v => { if (!box.IsKeyboardFocusWithin) box.Text = v?.ToString() ?? ""; };
        return box;
    }

    // ------------------------------------------------------------------ writes

    private async void Send(HPropInfo p, object value)
    {
        var r = await _client.SetAsync(_dev, p.Path, value);
        if (!r.Ok)
        {
            SetStatus(r.Error switch
            {
                "timeout" or "offline" => "нет ответа",
                "auth" => "нужен ключ доступа",
                "range" => $"{p.Label}: вне диапазона",
                "readonly" => $"{p.Label}: только чтение",
                _ => $"ошибка: {r.Error}",
            });
            Refresh([p.Path]);          // put the control back to the device's value
        }
        else if (_status.Text.Length > 0 && _dev.Online)
        {
            SetStatus("");
        }
    }

    // ------------------------------------------------------------------ colour helpers

    internal static Color Hue(double h)
    {
        double x = 1 - Math.Abs(h / 60 % 2 - 1);
        (double r, double g, double b) = (h % 360) switch
        {
            < 60 => (1.0, x, 0.0),
            < 120 => (x, 1.0, 0.0),
            < 180 => (0.0, 1.0, x),
            < 240 => (0.0, x, 1.0),
            < 300 => (x, 0.0, 1.0),
            _ => (1.0, 0.0, x),
        };
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    internal static double HueOf(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        if (d == 0) return 0;
        double h = max == r ? (g - b) / d % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        h *= 60;
        return h < 0 ? h + 360 : h;
    }
}
