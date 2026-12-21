using System.Text.Json.Serialization;

namespace DreamTray.Plugins.LanPower;

/// <summary>What the UI shows for a remembered PC.</summary>
internal enum PeerStatus
{
    /// <summary>DreamTray on it answered within the last few seconds.</summary>
    Online,
    /// <summary>Panel just opened; the first queries are still out.</summary>
    Checking,
    /// <summary>It said it was going to sleep.</summary>
    Asleep,
    /// <summary>It said it was hibernating.</summary>
    Hibernating,
    /// <summary>It said it was shutting down.</summary>
    Off,
    /// <summary>It said it was restarting, a short while ago.</summary>
    Restarting,
    /// <summary>A wake was sent and it has not answered yet.</summary>
    Waking,
    /// <summary>It answers ping but DreamTray on it does not (signed out, or DreamTray closed).</summary>
    UpWithoutDreamTray,
    /// <summary>Nothing answers, and it never said why.</summary>
    Offline,
}

/// <summary>
/// One remembered PC. The persisted part is plain properties; the runtime part is
/// marked <see cref="JsonIgnoreAttribute"/>. The service owns the live instances
/// and hands copies to the UI and to storage, so neither ever reads one while the
/// receive thread is writing it.
/// </summary>
internal sealed class Peer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<NicInfo> Nics { get; set; } = [];
    /// <summary>The address its packets last came from.</summary>
    public string? Ip { get; set; }
    public DateTime LastSeenUtc { get; set; }
    /// <summary>The last thing it said it was doing (a <see cref="PowerAction"/>), and when.</summary>
    public string? State { get; set; }
    public DateTime StateUtc { get; set; }
    /// <summary>Its messages are signed with our network key.</summary>
    public bool Trusted { get; set; }
    public List<string> Caps { get; set; } = [];
    public bool AcceptsCommands { get; set; }

    /// <summary>Its clock minus ours, ms — commands carry a timestamp in its time.</summary>
    [JsonIgnore] public long ClockOffsetMs { get; set; }
    [JsonIgnore] public DateTime WakeSentUtc { get; set; }
    [JsonIgnore] public DateTime PingSeenUtc { get; set; }
    /// <summary>Filled in on the copies handed to the UI.</summary>
    [JsonIgnore] public PeerStatus Status { get; set; }

    [JsonIgnore] public bool CanWake => Nics.Any(n => n.Mac.Length == 12);
    [JsonIgnore] public bool CanCommand => Status == PeerStatus.Online && Trusted && AcceptsCommands;
    [JsonIgnore] public bool CanHibernate => Caps.Contains(PowerAction.Hibernate);
    [JsonIgnore] public bool CanSleep => Caps.Contains(PowerAction.Sleep);

    public Peer Copy()
    {
        var c = (Peer)MemberwiseClone();
        c.Nics = Nics.Select(n => new NicInfo { Mac = n.Mac, Ip = n.Ip, Prefix = n.Prefix, Wireless = n.Wireless }).ToList();
        c.Caps = [.. Caps];
        return c;
    }
}
