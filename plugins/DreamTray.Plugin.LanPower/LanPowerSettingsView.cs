using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DreamTray.Plugins.LanPower;

/// <summary>
/// Plugin page in DreamTray's Settings: the network key and how to share it, what
/// this PC allows, the remembered PCs (wake, forget), and extra addresses for PCs
/// on another subnet.
/// </summary>
internal sealed class LanPowerSettingsView : UserControl
{
    private readonly LanPowerPlugin _plugin;
    private readonly StackPanel _list = new();
    private readonly TextBlock _listStatus = PluginUi.Caption("");
    private readonly TextBlock _keyStatus = PluginUi.Caption("");
    private readonly TextBox _key;
    private IDisposable? _interest;
    private string _signature = "";

    public LanPowerSettingsView(LanPowerPlugin plugin)
    {
        _plugin = plugin;

        // ---- network key
        _key = PluginUi.TextBox(plugin.NetworkKey, 190);
        _key.IsReadOnly = true;
        _key.FontFamily = new FontFamily("Consolas");
        var copy = PluginUi.Button("Copy", () =>
        {
            try { Clipboard.SetText(plugin.NetworkKey); _keyStatus.Text = "Copied."; }
            catch { _keyStatus.Text = "The clipboard is busy — try again."; }
        });
        var paste = PluginUi.TextBox("", 190);
        paste.FontFamily = new FontFamily("Consolas");
        var use = PluginUi.Button("Use this key", () =>
        {
            if (!NetworkKey.IsValid(paste.Text))
            {
                _keyStatus.Text = "That does not look like a network key.";
                return;
            }
            plugin.NetworkKey = paste.Text;
            _key.Text = plugin.NetworkKey;
            paste.Text = "";
            _keyStatus.Text = "Key changed. PCs with the same key appear as they answer.";
        });
        var regenerate = PluginUi.Button("Make a new key", () =>
        {
            plugin.NetworkKey = NetworkKey.Generate();
            _key.Text = plugin.NetworkKey;
            _keyStatus.Text = "New key made. Enter it on your other PCs to control them from here again.";
        });
        regenerate.HorizontalAlignment = HorizontalAlignment.Left;

        // ---- this PC
        var accept = PluginUi.Switch(plugin.AcceptCommands, v => plugin.AcceptCommands = v);
        var force = PluginUi.Switch(plugin.ForceCloseApps, v => plugin.ForceCloseApps = v);
        var nics = plugin.Service.LocalNics;
        string macs = nics.Count == 0
            ? "no network adapter found"
            : string.Join(", ", nics.Select(n => $"{n.MacDisplay}{(n.Wireless ? " (Wi-Fi)" : "")}").Distinct());
        var identity = PluginUi.Caption($"Shown to others as {LanPowerService.SelfName}. Adapters: {macs}.");
        var firewall = PluginUi.Caption(plugin.FirewallProblem ?? "");
        PluginUi.Foreground(firewall, "WarningBrush");
        firewall.Visibility = plugin.FirewallProblem == null ? Visibility.Collapsed : Visibility.Visible;
        var port = PluginUi.Caption(
            $"UDP port {Wire.Port} is in use by another program, so other PCs cannot find this one. It can still control them.");
        PluginUi.Foreground(port, "WarningBrush");
        port.Visibility = plugin.Service.Running && !plugin.Service.Listening ? Visibility.Visible : Visibility.Collapsed;

        // ---- remembered PCs
        var search = PluginUi.Button("Search now", () =>
        {
            _plugin.Service.Discover();
            _listStatus.Text = "Searching…";
        });
        search.HorizontalAlignment = HorizontalAlignment.Left;

        // ---- extra addresses
        var hosts = PluginUi.TextBox(plugin.ManualHosts, 190);
        hosts.LostKeyboardFocus += (_, _) => plugin.ManualHosts = hosts.Text.Trim();

        Content = PluginUi.Stack(
            PluginUi.Section("Network key", 0),
            Tight(PluginUi.Caption(
                "PCs with the same key find and control each other; a PC with another key is listed but cannot be " +
                "switched off from here. Copy this key into DreamTray on each of your PCs.")),
            PluginUi.LabelRow("This PC's key", PluginUi.Horizontal(_key, copy)),
            PluginUi.LabelRow("Key from another PC", PluginUi.Horizontal(paste, use)),
            regenerate,
            Tight(_keyStatus),

            PluginUi.Section("This PC"),
            PluginUi.LabelRow("Let other PCs put this PC to sleep or shut it down", accept),
            PluginUi.LabelRow("Close apps with unsaved work when shut down remotely", force),
            Tight(PluginUi.Caption(
                "Off: an app with unsaved work asks the person at this PC first, and the shutdown waits for the answer.")),
            identity,
            Tight(firewall),
            Tight(port),
            Tight(PluginUi.Caption(
                "To be woken up remotely, this PC needs Wake-on-LAN: enable it in the BIOS/UEFI (sometimes \"Power on by " +
                "PCI-E\", and ErP/deep sleep off), and in Device Manager → network adapter → Power Management tick \"Allow " +
                "this device to wake the computer\" and \"Only allow a magic packet\". Wired Ethernet is the reliable way; " +
                "most Wi-Fi adapters cannot wake a PC.")),

            PluginUi.Section("PCs on the network"),
            _listStatus,
            search,
            _list,

            PluginUi.Section("Other subnets"),
            PluginUi.LabelRow("Extra addresses", hosts),
            Tight(PluginUi.Caption(
                "IP addresses, separated by commas, of PCs that broadcasts do not reach (another subnet or VLAN).")));

        Fill();
        Loaded += (_, _) =>
        {
            _interest ??= plugin.Service.AcquireInterest();
            plugin.Service.Changed += Fill;
        };
        Unloaded += (_, _) =>
        {
            plugin.Service.Changed -= Fill;
            _interest?.Dispose();
            _interest = null;
        };
    }

    /// <summary>A caption that belongs to the row above it, not a row of its own.</summary>
    private static FrameworkElement Tight(FrameworkElement e)
    {
        e.Margin = new Thickness(0, 4, 0, 0);
        return e;
    }

    private void Fill()
    {
        if (!_plugin.Service.Running)
        {
            _listStatus.Text = "The plugin is turned off.";
            _list.Children.Clear();
            _signature = "";
            return;
        }
        var peers = _plugin.Service.Peers;
        string signature = string.Join("|", peers.Select(p =>
            $"{p.Id}/{p.Name}/{PluginUi.StatusText(p)}/{p.Ip}/{string.Join(",", p.Nics.Select(n => n.Mac))}"));
        if (signature == _signature) return;
        _signature = signature;

        _listStatus.Text = peers.Count == 0
            ? "None found yet. The other PCs need DreamTray running with this plugin turned on, on the same network."
            : $"{peers.Count} remembered, {peers.Count(p => p.Status == PeerStatus.Online)} online.";
        _list.Children.Clear();
        foreach (var p in peers) _list.Children.Add(PeerCard(p));
    }

    private FrameworkElement PeerCard(Peer p)
    {
        var title = PluginUi.Body(p.Name);
        title.FontWeight = FontWeights.SemiBold;
        var state = PluginUi.Caption(PluginUi.StatusText(p));
        state.TextWrapping = TextWrapping.NoWrap;
        PluginUi.Foreground(state, PluginUi.StatusBrush(p));

        string macs = p.Nics.Count == 0
            ? "MAC unknown — cannot be woken"
            : string.Join(", ", p.Nics.Select(n => $"{n.MacDisplay}{(n.Wireless ? " (Wi-Fi)" : "")}").Distinct());
        var meta = PluginUi.Caption($"{p.Ip ?? "address unknown"} · {macs}");
        meta.Margin = new Thickness(0, 2, 0, 0);

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        void Add(string text, Action a, bool enabled = true)
        {
            var b = PluginUi.Button(text, a);
            b.Margin = new Thickness(0, 0, 8, 0);
            b.IsEnabled = enabled;
            buttons.Children.Add(b);
        }
        Add("Wake", () => _plugin.Service.Wake(p.Id), p.CanWake && p.Status != PeerStatus.Online);
        Add("Forget", () => _plugin.Service.Forget(p.Id));

        var card = PluginUi.Card(PluginUi.Stack(PluginUi.Row(title, state), meta, buttons));
        card.Margin = new Thickness(0, 8, 0, 0);
        return card;
    }
}
