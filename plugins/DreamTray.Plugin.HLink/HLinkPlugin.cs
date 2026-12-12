using System.Windows;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// Smart-home devices speaking HLink (ESP32/ESP8266 firmware in
/// Documents/PlatformIO/Projects/HLink): lights, effects, sensors, covers.
///
/// There is no server: devices announce themselves on the LAN, describe their own
/// controls and push changes to whoever subscribed. This plugin is one more client
/// of that network, on equal terms with the E-INK panel. It holds no device state
/// of its own beyond a cache, so it can be switched off at any time without
/// affecting the house.
/// </summary>
public sealed class HLinkPlugin : DreamPluginBase
{
    internal HLinkClient Client { get; } = new();

    public override string Id => "hlink";
    public override string Name => "HLink — умный дом";
    public override string Description => "Управление устройствами HLink (свет, подсветка, датчики) в локальной сети.";
    public override string Version => "1.0";

    internal string AccessKey
    {
        get => Host.Storage.Get("key", "");
        set { Host.Storage.Set("key", value); Client.Key = value; }
    }

    internal string ManualHosts
    {
        get => Host.Storage.Get("hosts", "");
        set { Host.Storage.Set("hosts", value); Client.ManualHosts = SplitHosts(value); Client.Discover(); }
    }

    public override void Initialize(IPluginHost host)
    {
        base.Initialize(host);
        Client.Post = a =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) a();
            else dispatcher.BeginInvoke(a);
        };
        Client.Log = host.Log;
    }

    public override void Start()
    {
        if (Client.Running) return;
        Client.Key = AccessKey;
        Client.ManualHosts = SplitHosts(ManualHosts);
        try
        {
            Client.Start();
            Host.Log("hlink: started");
        }
        catch (Exception e)
        {
            Host.Log("hlink: failed to start: " + e.Message);
        }
    }

    public override void Stop()
    {
        Client.Stop();
        Host.Log("hlink: stopped");
    }

    public override FrameworkElement? CreateSettingsView() => new HLinkSettingsView(this);

    public override IEnumerable<IWidgetFactory> Widgets => [new HLinkWidgetFactory(this)];

    public override void Dispose()
    {
        Client.Dispose();
        base.Dispose();
    }

    private static string[] SplitHosts(string s) =>
        s.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
