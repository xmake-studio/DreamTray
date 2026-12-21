using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace DreamTray.Plugins.LanPower;

internal sealed class LanPowerWidgetFactory(LanPowerPlugin plugin) : IWidgetFactory
{
    public string TypeId => "lanpower.pcs";
    public string DisplayName => "LAN PCs";
    public string Description =>
        "Your other PCs running DreamTray: put them to sleep, shut them down, or wake them up over the network.";
    public string Glyph => "\uE839"; // Ethernet
    public IWidget Create(IWidgetContext context) => new LanPowerWidget(plugin);
}

/// <summary>
/// Every remembered PC as a row: a status dot, its name and state, and the
/// actions that make sense for that state — sleep and power when it is up, wake
/// when it is not. A power action is never one click: the button opens a
/// confirmation line under the row, which also offers the less common variant
/// (hibernate next to sleep, restart next to shut down) and goes away by itself.
///
/// The list is rebuilt whenever what it shows changes; everything the user is in
/// the middle of (an open confirmation, a command in flight, a result message)
/// lives in fields here, so a rebuild never loses it.
/// </summary>
internal sealed class LanPowerWidget : IWidget
{
    private enum Ask { None, Sleep, Power }

    private static readonly TimeSpan ConfirmFor = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan NoteFor = TimeSpan.FromSeconds(8);

    private readonly LanPowerPlugin _plugin;
    private readonly StackPanel _root = new();
    private readonly TextBlock _accessory = PluginUi.Caption("");
    private readonly HashSet<string> _busy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Text, bool Error, DateTime Until)> _notes = new(StringComparer.Ordinal);
    private IDisposable? _interest;
    private bool _visible;
    private string _signature = "";
    private string? _askId;
    private Ask _ask;
    private DateTime _askUntil;

    public LanPowerWidget(LanPowerPlugin plugin)
    {
        _plugin = plugin;
        _accessory.TextWrapping = TextWrapping.NoWrap;
        Service.Changed += OnChanged;
        Render(force: true);
    }

    private LanPowerService Service => _plugin.Service;

    public string Title => "LAN PCs";
    public FrameworkElement View => _root;
    public FrameworkElement? HeaderAccessory => _accessory;

    public void OnVisibilityChanged(bool visible)
    {
        _visible = visible;
        if (visible)
        {
            _interest ??= Service.AcquireInterest();
            Render(force: false);
        }
        else
        {
            _interest?.Dispose();
            _interest = null;
            _askId = null;
            _ask = Ask.None;
        }
    }

    private void OnChanged()
    {
        if (_visible) Render(force: false);
    }

    // ------------------------------------------------------------------ rendering

    private void Render(bool force)
    {
        var now = DateTime.UtcNow;
        if (_askId != null && now > _askUntil) { _askId = null; _ask = Ask.None; }
        foreach (var id in _notes.Where(n => now > n.Value.Until).Select(n => n.Key).ToList()) _notes.Remove(id);

        var peers = Service.Running ? Service.Peers : [];
        // Rebuilding on every 2-second tick would flicker the hover state off the
        // buttons; only rebuild when something on screen would actually change.
        string signature = string.Join("|", peers.Select(p =>
            $"{p.Id}/{p.Name}/{PluginUi.StatusText(p)}/{p.Trusted}/{p.AcceptsCommands}/{p.CanWake}/{p.CanHibernate}/" +
            $"{_busy.Contains(p.Id)}/{_notes.GetValueOrDefault(p.Id).Text}"))
            + $"#{_askId}/{_ask}#{Service.Running}";
        if (!force && signature == _signature) return;
        _signature = signature;

        _root.Children.Clear();
        int online = peers.Count(p => p.Status == PeerStatus.Online);
        _accessory.Text = peers.Count == 0 ? "" : $"{online} of {peers.Count} online";

        if (!Service.Running)
        {
            _root.Children.Add(PluginUi.Caption("The LAN power plugin is turned off."));
            return;
        }
        if (peers.Count == 0)
        {
            _root.Children.Add(PluginUi.Caption(
                "No other PCs yet. Turn on the LAN power plugin in DreamTray on your other PCs and give them all " +
                "the same network key (Settings → Plugins → LAN power) — they show up here by themselves."));
            return;
        }

        foreach (var p in peers)
        {
            var row = PeerRow(p);
            if (_root.Children.Count > 0) row.Margin = new Thickness(0, 10, 0, 0);
            _root.Children.Add(row);
        }
    }

    private FrameworkElement PeerRow(Peer p)
    {
        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 10, 0),
        };
        PluginUi.Fill(dot, PluginUi.StatusBrush(p));

        var name = PluginUi.Body(p.Name);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var note = _notes.GetValueOrDefault(p.Id);
        var status = PluginUi.Caption(note.Text ?? PluginUi.StatusText(p));
        if (note.Text != null && note.Error) PluginUi.Foreground(status, "DangerBrush");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name);
        text.Children.Add(status);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        bool busy = _busy.Contains(p.Id);
        if (p.CanCommand)
        {
            if (p.CanSleep || p.CanHibernate)
                actions.Children.Add(PluginUi.IconButton("\uE708", "Sleep…", () => OpenAsk(p.Id, Ask.Sleep)));
            actions.Children.Add(PluginUi.IconButton("\uE7E8", "Shut down or restart…", () => OpenAsk(p.Id, Ask.Power)));
            actions.IsEnabled = !busy;
        }
        else if (p.Status != PeerStatus.Online && p.CanWake)
        {
            var wake = PluginUi.Button("Wake", () => DoWake(p));
            wake.ToolTip = "Send a Wake-on-LAN packet to " + string.Join(", ", p.Nics.Select(n => n.MacDisplay).Distinct());
            actions.Children.Add(wake);
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 1);
        Grid.SetColumn(actions, 2);
        actions.Margin = new Thickness(8, 0, 0, 0);
        grid.Children.Add(dot);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        if (_askId != p.Id || _ask == Ask.None || !p.CanCommand) return grid;

        var panel = new StackPanel();
        panel.Children.Add(grid);
        panel.Children.Add(ConfirmStrip(p));
        return panel;
    }

    /// <summary>"Put X to sleep?" over [Sleep] [Hibernate] [Cancel], under the row.</summary>
    private FrameworkElement ConfirmStrip(Peer p)
    {
        var strip = new StackPanel { Margin = new Thickness(18, 6, 0, 0) };
        strip.Children.Add(PluginUi.Caption(_ask == Ask.Sleep ? $"Put {p.Name} to sleep?" : $"Turn off {p.Name}?"));
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        strip.Children.Add(buttons);

        void Add(string label, Action a, bool accent = false)
        {
            var b = PluginUi.Button(label, a, accent);
            b.Margin = new Thickness(0, 0, 6, 4);
            buttons.Children.Add(b);
        }

        if (_ask == Ask.Sleep)
        {
            if (p.CanSleep) Add("Sleep", () => Run(p, PowerAction.Sleep), accent: true);
            if (p.CanHibernate) Add("Hibernate", () => Run(p, PowerAction.Hibernate), accent: !p.CanSleep);
        }
        else
        {
            Add("Shut down", () => Run(p, PowerAction.Shutdown), accent: true);
            Add("Restart", () => Run(p, PowerAction.Restart));
        }
        Add("Cancel", CloseAsk);
        return strip;
    }

    // ------------------------------------------------------------------ actions

    private void OpenAsk(string id, Ask ask)
    {
        bool same = _askId == id && _ask == ask;
        _askId = same ? null : id;
        _ask = same ? Ask.None : ask;
        _askUntil = DateTime.UtcNow + ConfirmFor;
        Render(force: false);
    }

    private void CloseAsk()
    {
        _askId = null;
        _ask = Ask.None;
        Render(force: false);
    }

    private async void Run(Peer p, string action)
    {
        _askId = null;
        _ask = Ask.None;
        _busy.Add(p.Id);
        _notes[p.Id] = ("Sending…", false, DateTime.UtcNow + NoteFor);
        Render(force: false);

        string? error;
        try { error = await Service.SendCommandAsync(p.Id, action); }
        catch (Exception e) { error = e.Message; }

        _busy.Remove(p.Id);
        _notes[p.Id] = error == null
            ? (action switch
            {
                PowerAction.Sleep => "Going to sleep…",
                PowerAction.Hibernate => "Hibernating…",
                PowerAction.Restart => "Restarting…",
                _ => "Shutting down…",
            }, false, DateTime.UtcNow + NoteFor)
            : ($"Not done: {error}", true, DateTime.UtcNow + NoteFor);
        Render(force: false);
    }

    private void DoWake(Peer p)
    {
        if (!Service.Wake(p.Id))
            _notes[p.Id] = ("No MAC address known for it yet", true, DateTime.UtcNow + NoteFor);
        Render(force: false);
    }

    public void Dispose()
    {
        Service.Changed -= OnChanged;
        _interest?.Dispose();
        _interest = null;
    }
}
