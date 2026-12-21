using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DreamTray.Plugins.LanPower;

/// <summary>
/// Theme-aware control builders. DreamTray's control styles are ordinary
/// application resources, so looking them up by key gives the plugin the same
/// Windows 11 look as the built-in widgets, light/dark switching included.
/// </summary>
internal static class PluginUi
{
    internal static Style? Style(string key) => Application.Current?.TryFindResource(key) as Style;

    public static TextBlock Body(string text) => new() { Text = text, Style = Style("BodyText") };

    public static TextBlock Caption(string text) => new()
    {
        Text = text,
        Style = Style("CaptionText"),
        TextWrapping = TextWrapping.Wrap,
    };

    public static TextBlock Section(string text, double top = 18) => new()
    {
        Text = text,
        Style = Style("BodyText"),
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, top, 0, 0),
    };

    public static TextBox TextBox(string text, double width = 180) =>
        new() { Text = text, Style = Style("FluentTextBox"), Width = width };

    public static Border Card(UIElement child) => new() { Style = Style("Card"), Child = child };

    public static Button Button(string text, Action onClick, bool accent = false)
    {
        var button = new Button { Content = text, Style = Style(accent ? "AccentButton" : "FluentButton") };
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>Square transparent button holding one Segoe Fluent glyph.</summary>
    public static Button IconButton(string glyph, string tooltip, Action onClick)
    {
        var button = new Button { Content = glyph, Style = Style("IconButton"), ToolTip = tooltip };
        button.Click += (_, _) => onClick();
        return button;
    }

    public static ToggleButton Switch(bool initial, Action<bool> onChanged)
    {
        var toggle = new ToggleButton { IsChecked = initial, Style = Style("ToggleSwitch") };
        toggle.Checked += (_, _) => onChanged(true);
        toggle.Unchecked += (_, _) => onChanged(false);
        return toggle;
    }

    /// <summary>Label left, control right — matches the host's widget rows.</summary>
    public static Grid Row(UIElement left, UIElement right, double topMargin = 0)
    {
        var grid = new Grid { Margin = new Thickness(0, topMargin, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        if (left is FrameworkElement fl) fl.VerticalAlignment = VerticalAlignment.Center;
        if (left is TextBlock tb) tb.TextWrapping = TextWrapping.Wrap;
        if (right is FrameworkElement fr)
        {
            fr.VerticalAlignment = VerticalAlignment.Center;
            fr.Margin = new Thickness(8, 0, 0, 0);
        }
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    public static Grid LabelRow(string label, UIElement right, double topMargin = 0) =>
        Row(Body(label), right, topMargin);

    public static StackPanel Horizontal(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var child in children)
        {
            if (child is FrameworkElement fe && panel.Children.Count > 0 && fe.Margin == default)
                fe.Margin = new Thickness(6, 0, 0, 0);
            panel.Children.Add(child);
        }
        return panel;
    }

    /// <summary>
    /// Vertical stack with the host's settings-card rhythm: every child that has not
    /// asked for a margin of its own gets the standard gap above it.
    /// </summary>
    public static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) Add(panel, child);
        return panel;
    }

    public static void Add(Panel panel, UIElement child)
    {
        if (child is FrameworkElement fe && panel.Children.Count > 0 && fe.Margin == default)
            fe.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(child);
    }

    public static void Foreground(TextBlock t, string brushKey) =>
        t.SetResourceReference(TextBlock.ForegroundProperty, brushKey);

    public static void Fill(System.Windows.Shapes.Shape s, string brushKey) =>
        s.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brushKey);

    // ------------------------------------------------------------------ status text

    /// <summary>Theme brush key for a status dot.</summary>
    public static string StatusBrush(Peer p) => p.Status switch
    {
        PeerStatus.Online => p.Trusted ? "SuccessBrush" : "WarningBrush",
        PeerStatus.Waking or PeerStatus.Restarting or PeerStatus.UpWithoutDreamTray => "WarningBrush",
        _ => "TextSecondary",
    };

    public static string StatusText(Peer p)
    {
        var now = DateTime.UtcNow;
        return p.Status switch
        {
            PeerStatus.Online when !p.Trusted => "Online · different network key",
            PeerStatus.Online when !p.AcceptsCommands => "Online · remote power control is off there",
            PeerStatus.Online => $"Online · {p.Ip}",
            PeerStatus.Checking => "Checking…",
            PeerStatus.Asleep => $"Asleep · {Ago(now - p.StateUtc)}",
            PeerStatus.Hibernating => $"Hibernating · {Ago(now - p.StateUtc)}",
            PeerStatus.Off => $"Shut down · {Ago(now - p.StateUtc)}",
            PeerStatus.Restarting => "Restarting…",
            PeerStatus.Waking => "Waking up…",
            PeerStatus.UpWithoutDreamTray => "Awake · DreamTray not answering (signed out?)",
            _ => p.LastSeenUtc == default ? "Offline" : $"Offline · last seen {Ago(now - p.LastSeenUtc)}",
        };
    }

    public static string Ago(TimeSpan t) =>
        t < TimeSpan.FromMinutes(1) ? "just now"
        : t < TimeSpan.FromHours(1) ? $"{(int)t.TotalMinutes} min ago"
        : t < TimeSpan.FromDays(1) ? $"{(int)t.TotalHours} h ago"
        : t < TimeSpan.FromDays(60) ? $"{(int)t.TotalDays} d ago"
        : "long ago";

    public static Brush? Resource(string key) => Application.Current?.TryFindResource(key) as Brush;
}
