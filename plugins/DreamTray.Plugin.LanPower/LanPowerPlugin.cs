using System.Windows;

namespace DreamTray.Plugins.LanPower;

/// <summary>
/// Your other PCs, from the tray: every PC running DreamTray with this plugin
/// finds the others on the local network and remembers them, and can put any of
/// them to sleep, hibernate, restart or shut it down — and wake it again with
/// Wake-on-LAN, which needs nothing running on the sleeping machine, only the MAC
/// address remembered from when it was last up.
///
/// Control is gated by a shared network key: every message is signed with it, so
/// only PCs that were given the same key can switch each other off.
/// </summary>
public sealed class LanPowerPlugin : DreamPluginBase
{
    private string? _firewallProblem;

    internal LanPowerService Service { get; private set; } = null!;

    public override string Id => "lanpower";
    public override string Name => "LAN power";
    public override string Description =>
        "Finds your other PCs running DreamTray on the local network, and puts them to sleep, shuts them down or wakes them up (Wake-on-LAN).";
    public override string Version => "1.0";

    /// <summary>Why other PCs may not be able to find this one, or null.</summary>
    internal string? FirewallProblem => _firewallProblem;

    internal string NetworkKey
    {
        get => Host.Storage.Get("key", "");
        set
        {
            string formatted = LanPower.NetworkKey.Format(value);
            Host.Storage.Set("key", formatted);
            Host.Storage.Save();
            Service.SetNetworkKey(formatted);
        }
    }

    /// <summary>Let other PCs with the key put this one to sleep or shut it down.</summary>
    internal bool AcceptCommands
    {
        get => Host.Storage.Get("acceptCommands", true);
        set { Host.Storage.Set("acceptCommands", value); if (Service.Running) Service.Discover(); }
    }

    /// <summary>On a remote shutdown/restart, close apps even if they hold unsaved work.</summary>
    internal bool ForceCloseApps
    {
        get => Host.Storage.Get("forceCloseApps", false);
        set => Host.Storage.Set("forceCloseApps", value);
    }

    /// <summary>Addresses to query directly — PCs on another subnet, where broadcasts do not reach.</summary>
    internal string ManualHosts
    {
        get => Host.Storage.Get("hosts", "");
        set
        {
            Host.Storage.Set("hosts", value);
            Service.ManualHosts = SplitHosts(value);
            if (Service.Running) Service.Discover();
        }
    }

    public override void Initialize(IPluginHost host)
    {
        base.Initialize(host);

        // Our own id, not the Windows MachineGuid: cloned disk images share that one,
        // and two PCs with the same id would each take the other for itself.
        string id = host.Storage.Get("machineId", "");
        if (id.Length == 0)
        {
            id = Guid.NewGuid().ToString("N");
            host.Storage.Set("machineId", id);
        }
        if (!LanPower.NetworkKey.IsValid(host.Storage.Get("key", "")))
            host.Storage.Set("key", LanPower.NetworkKey.Generate());

        Service = new LanPowerService(id, Version)
        {
            Post = a =>
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null) a();
                else dispatcher.BeginInvoke(a);
            },
            Log = host.Log,
            Notify = host.Notify,
            Save = peers => Host.Storage.Set("peers", peers),
            AcceptCommands = () => AcceptCommands,
            ForceCloseApps = () => ForceCloseApps,
        };
        Service.SetNetworkKey(NetworkKey);
        Service.ManualHosts = SplitHosts(ManualHosts);
        try
        {
            Service.Load(host.Storage.Get<List<Peer>>("peers", []));
        }
        catch (Exception e)
        {
            host.Log("lanpower: could not read the remembered PCs: " + e.Message);
        }
    }

    public override void Start()
    {
        if (Service.Running) return;
        try
        {
            Service.Start();
            Host.Log($"lanpower: started ({(Service.Listening ? "listening" : "not listening")} on UDP {Wire.Port})");
        }
        catch (Exception e)
        {
            Host.Log("lanpower: failed to start: " + e.Message);
            return;
        }
        // netsh takes a moment; keep it off the startup path.
        _ = Task.Run(() =>
        {
            _firewallProblem = Firewall.EnsureRule(Host.Log);
            if (_firewallProblem != null) Host.Log("lanpower: " + _firewallProblem);
        });
    }

    public override void Stop()
    {
        if (!Service.Running) return;
        Service.Stop();
        Host.Log("lanpower: stopped");
    }

    public override FrameworkElement? CreateSettingsView() => new LanPowerSettingsView(this);

    public override IEnumerable<IWidgetFactory> Widgets => [new LanPowerWidgetFactory(this)];

    public override void Dispose()
    {
        Service.Dispose();
        base.Dispose();
    }

    private static string[] SplitHosts(string s) =>
        s.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
