using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace DreamTray.Plugins.LanPower;

/// <summary>
/// Finds the other PCs running this plugin, remembers them, and carries power
/// commands between them. UI-agnostic: events go through <see cref="Post"/>,
/// which the plugin points at the WPF dispatcher.
///
/// Idle cost is one UDP socket blocked in a receive. The machine announces itself
/// when it starts, wakes, gets a new address, or is asked; it says goodbye when it
/// goes to sleep or shuts down. Polling — a query to every remembered PC every few
/// seconds, plus an ICMP ping for the ones whose DreamTray is silent — runs only
/// while someone holds an <see cref="AcquireInterest"/> handle, i.e. while the
/// widget or the settings page is on screen.
/// </summary>
internal sealed class LanPowerService : IDisposable
{
    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(2);
    /// <summary>Queries go out every other tick; three missed answers make a PC offline.</summary>
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(13);
    private static readonly TimeSpan CheckingWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WakeWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(3);
    /// <summary>A command whose timestamp is further than this from our clock is refused.</summary>
    private const long ClockToleranceMs = 120_000;
    /// <summary>How long a handled command is remembered, to re-ack retries and refuse replays.</summary>
    private static readonly TimeSpan HandledMemory = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, Peer> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, TaskCompletionSource<Message>> _pending = [];
    private readonly Dictionary<(string From, uint Rid), (DateTime At, Message Ack)> _handled = [];
    private readonly string _version;
    private UdpClient? _sock;
    private CancellationTokenSource? _cts;
    private Timer? _timer;
    private Timer? _announceSoon;
    private int _interest;
    private int _tick;
    private DateTime _interestSinceUtc;
    private byte[] _key = [];
    private List<NicInfo> _nics = [];
    private List<string> _caps = [];
    private DateTime _byeSentUtc;
    private uint _rid = (uint)Random.Shared.Next(1, int.MaxValue);

    public LanPowerService(string selfId, string version)
    {
        SelfId = selfId;
        _version = version;
    }

    public string SelfId { get; }
    public static string SelfName => Environment.MachineName;

    /// <summary>False when port 4749 was taken: this PC can then control others but not be found.</summary>
    public bool Listening { get; private set; }
    public bool Running => _sock != null;

    /// <summary>Runs an event callback; the plugin sets this to the UI dispatcher.</summary>
    public Action<Action> Post { get; set; } = a => a();
    public Action<string> Log { get; set; } = _ => { };
    /// <summary>Tells the person at this PC that someone else is turning it off.</summary>
    public Action<string, string> Notify { get; set; } = (_, _) => { };
    /// <summary>Called (on the UI thread) with a copy of the list whenever it should be saved.</summary>
    public Action<List<Peer>> Save { get; set; } = _ => { };

    public Func<bool> AcceptCommands { get; set; } = () => false;
    public Func<bool> ForceCloseApps { get; set; } = () => false;
    public IReadOnlyList<string> ManualHosts { get; set; } = [];

    /// <summary>
    /// Something about the list changed. Also raised on every tick while an interest
    /// is held, so time-based statuses (checking → offline) move along.
    /// </summary>
    public event Action? Changed;

    public List<NicInfo> LocalNics { get { lock (_gate) return [.. _nics]; } }

    public void SetNetworkKey(string key)
    {
        lock (_gate) _key = Wire.DeriveKey(key);
        if (Running) Announce(query: true);
    }

    public void Load(IEnumerable<Peer> peers)
    {
        lock (_gate)
            foreach (var p in peers)
                if (p.Id.Length > 0 && p.Id != SelfId) _peers[p.Id] = p;
    }

    /// <summary>Copies, sorted by name, with <see cref="Peer.Status"/> filled in.</summary>
    public List<Peer> Peers
    {
        get
        {
            var now = DateTime.UtcNow;
            lock (_gate)
                return _peers.Values
                    .Select(p => { var c = p.Copy(); c.Status = StatusOf(p, now); return c; })
                    .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
        }
    }

    private PeerStatus StatusOf(Peer p, DateTime now)
    {
        bool gone = p.State != null && p.StateUtc >= p.LastSeenUtc;
        if (!gone && now - p.LastSeenUtc < OnlineWindow) return PeerStatus.Online;
        // A machine on its way down still answers ping for a few seconds after its
        // goodbye; only a reply well after it means it has come back up.
        bool pinged = now - p.PingSeenUtc < OnlineWindow &&
                      (!gone || p.PingSeenUtc - p.StateUtc > TimeSpan.FromSeconds(20));
        if (pinged) return PeerStatus.UpWithoutDreamTray;
        if (p.WakeSentUtc > p.LastSeenUtc && now - p.WakeSentUtc < WakeWindow) return PeerStatus.Waking;
        if (gone && p.State == PowerAction.Restart && now - p.StateUtc < RestartWindow) return PeerStatus.Restarting;
        if (gone)
            return p.State switch
            {
                PowerAction.Sleep => PeerStatus.Asleep,
                PowerAction.Hibernate => PeerStatus.Hibernating,
                PowerAction.Shutdown => PeerStatus.Off,
                _ => PeerStatus.Offline,
            };
        if (_interest > 0 && now - _interestSinceUtc < CheckingWindow) return PeerStatus.Checking;
        return PeerStatus.Offline;
    }

    // ------------------------------------------------------------------ lifecycle

    public void Start()
    {
        if (_sock != null) return;
        var sock = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        // Without this, an ICMP "port unreachable" from a PC whose DreamTray just
        // closed turns the next receive into a SocketException (WSAECONNRESET).
        const int SIO_UDP_CONNRESET = -1744830452;
        try { sock.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { /* not Windows */ }
        try
        {
            sock.Client.Bind(new IPEndPoint(IPAddress.Any, Wire.Port));
            Listening = true;
        }
        catch (SocketException e)
        {
            // Another program holds the port. Replies to our own queries still come
            // back to whatever port we send from, so this PC can still control others.
            Log($"lanpower: port {Wire.Port} unavailable ({e.SocketErrorCode}); this PC will not be discoverable");
            sock.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            Listening = false;
        }
        lock (_gate)
        {
            _nics = LocalMachine.Nics();
            _caps = LocalMachine.Capabilities();
        }
        _sock = sock;
        _cts = new CancellationTokenSource();
        _ = ReceiveLoop(sock, _cts.Token);
        if (_interest > 0) _timer = new Timer(_ => Tick(), null, TimeSpan.Zero, TickEvery);
        _announceSoon = new Timer(_ => { RefreshNics(); Announce(query: true); });

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;

        Announce(query: true);
        // Wi-Fi in particular drops broadcasts now and then; a second one is cheap.
        _announceSoon.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
    }

    public void Stop()
    {
        if (_sock == null) return;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        _timer?.Dispose();
        _timer = null;
        _announceSoon?.Dispose();
        _announceSoon = null;
        _cts?.Cancel();
        _sock.Dispose();
        _sock = null;
        Listening = false;
        lock (_gate)
        {
            foreach (var t in _pending.Values) t.TrySetCanceled();
            _pending.Clear();
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Hold while statuses must be live (the widget or the settings page is on
    /// screen). The first holder starts the polling; the last one to leave stops it.
    /// </summary>
    public IDisposable AcquireInterest()
    {
        if (Interlocked.Increment(ref _interest) == 1)
        {
            _interestSinceUtc = DateTime.UtcNow;
            _tick = 0;
            if (_sock != null) _timer ??= new Timer(_ => Tick(), null, TimeSpan.Zero, TickEvery);
        }
        return new Releaser(this);
    }

    private sealed class Releaser(LanPowerService s) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0 && Interlocked.Decrement(ref s._interest) == 0)
            {
                s._timer?.Dispose();
                s._timer = null;
            }
        }
    }

    /// <summary>Broadcast a query now: the "search" button.</summary>
    public void Discover() => Announce(query: true);

    public void Forget(string id)
    {
        lock (_gate) _peers.Remove(id);
        RequestSave();
        RaiseChanged();
    }

    // ------------------------------------------------------------------ polling

    private void Tick()
    {
        int tick = Interlocked.Increment(ref _tick) - 1;
        if (tick % 2 == 0)
        {
            // Every 4 s: ask each remembered PC directly. Every 30 s, and whenever a
            // PC is being woken, also broadcast — a PC that got a new address from
            // DHCP only answers that way.
            List<Peer> peers;
            lock (_gate) peers = _peers.Values.Select(p => p.Copy()).ToList();
            var now = DateTime.UtcNow;
            bool waking = peers.Any(p => p.WakeSentUtc > p.LastSeenUtc && now - p.WakeSentUtc < WakeWindow);
            if (tick % 15 == 0 || waking) Announce(query: true);
            else
            {
                var hello = Seal(HelloMessage(query: true));
                foreach (var p in peers)
                    if (IPAddress.TryParse(p.Ip, out var ip)) SendTo(hello, new IPEndPoint(ip, Wire.Port));
            }
            foreach (var p in peers)
                if (now - p.LastSeenUtc > TimeSpan.FromSeconds(5)) _ = PingAsync(p.Id, p.Ip);
        }
        PruneHandled();
        RaiseChanged();
    }

    /// <summary>
    /// ICMP echo for a PC whose DreamTray is silent — up at the sign-in screen after
    /// a wake, say. Windows Firewall drops echo requests on many networks, so a
    /// missing reply proves nothing; a reply proves the machine is awake.
    /// </summary>
    private async Task PingAsync(string id, string? ip)
    {
        if (!IPAddress.TryParse(ip, out var addr)) return;
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(addr, 1000).ConfigureAwait(false);
            if (reply.Status != IPStatus.Success) return;
            lock (_gate)
                if (_peers.TryGetValue(id, out var p)) p.PingSeenUtc = DateTime.UtcNow;
        }
        catch { /* no route, no permission */ }
    }

    // ------------------------------------------------------------------ sending

    private Message HelloMessage(bool query)
    {
        lock (_gate)
            return new Message
            {
                Type = Msg.Hello,
                From = SelfId,
                Name = SelfName,
                Time = Now(),
                Query = query,
                Nics = _nics,
                Caps = _caps,
                AcceptsCommands = AcceptCommands(),
                Version = _version,
            };
    }

    /// <summary>Broadcast on every local subnet, and unicast to remembered and manual addresses.</summary>
    private void Announce(bool query) => Broadcast(Seal(HelloMessage(query)));

    private void Broadcast(byte[] packet)
    {
        if (_sock == null) return;
        var sent = new HashSet<IPAddress>();
        foreach (var b in LocalMachine.BroadcastAddresses())
            if (sent.Add(b)) SendTo(packet, new IPEndPoint(b, Wire.Port));
        // Unicast as well: broadcasts get lost on Wi-Fi and stop at routers.
        List<string?> known;
        lock (_gate) known = _peers.Values.Select(p => p.Ip).ToList();
        foreach (var host in known.Concat(ManualHosts))
            if (IPAddress.TryParse(host?.Trim(), out var ip) && sent.Add(ip))
                SendTo(packet, new IPEndPoint(ip, Wire.Port));
    }

    private void SendBye(string action)
    {
        _byeSentUtc = DateTime.UtcNow;
        var packet = Seal(new Message { Type = Msg.Bye, From = SelfId, Name = SelfName, Time = Now(), Action = action });
        Broadcast(packet);
        Broadcast(packet);
    }

    private byte[] Seal(Message m)
    {
        byte[] key;
        lock (_gate) key = _key;
        return Wire.Seal(m, key);
    }

    private void SendTo(byte[] packet, IPEndPoint ep)
    {
        try { _sock?.Send(packet, packet.Length, ep); }
        catch { /* unreachable network, socket closed */ }
    }

    /// <summary>
    /// Ask a PC to sleep, hibernate, shut down or restart. Resolves with null once it
    /// has acknowledged, or with a reason it was not done.
    /// </summary>
    public async Task<string?> SendCommandAsync(string id, string action)
    {
        Peer p;
        lock (_gate)
        {
            if (!_peers.TryGetValue(id, out var live)) return "that PC is no longer in the list";
            p = live.Copy();
        }
        if (!p.Trusted) return "it uses a different network key";
        if (!IPAddress.TryParse(p.Ip, out var ip)) return "its address is unknown";
        if (_sock == null) return "the plugin is stopped";

        uint rid;
        var tcs = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            rid = ++_rid;
            if (rid == 0) rid = ++_rid;
            _pending[rid] = tcs;
        }
        var packet = Seal(new Message
        {
            Type = Msg.Command,
            From = SelfId,
            Name = SelfName,
            To = p.Id,
            Rid = rid,
            Action = action,
            Time = Now() + p.ClockOffsetMs,
        });
        var ep = new IPEndPoint(ip, Wire.Port);
        try
        {
            // UDP: resend until acknowledged. The request id makes a retry harmless.
            for (int attempt = 0; attempt < 4 && !tcs.Task.IsCompleted; attempt++)
            {
                SendTo(packet, ep);
                await Task.WhenAny(tcs.Task, Task.Delay(attempt < 3 ? 400 : 1200)).ConfigureAwait(false);
            }
            if (!tcs.Task.IsCompletedSuccessfully) return "it did not answer";
            var ack = tcs.Task.Result;
            if (!ack.Ok) return ack.Error ?? "it refused";
            lock (_gate)
                if (_peers.TryGetValue(id, out var live))
                {
                    live.State = action;
                    live.StateUtc = DateTime.UtcNow;
                }
            RequestSave();
            RaiseChanged();
            Log($"lanpower: {p.Name} acknowledged {action}");
            return null;
        }
        finally
        {
            lock (_gate) _pending.Remove(rid);
        }
    }

    /// <summary>Send Wake-on-LAN to a remembered PC. Returns false when there is no MAC to send to.</summary>
    public bool Wake(string id)
    {
        Peer p;
        lock (_gate)
        {
            if (!_peers.TryGetValue(id, out var live) || !live.CanWake) return false;
            live.WakeSentUtc = DateTime.UtcNow;
            p = live.Copy();
        }
        var macs = p.Nics.Select(n => n.Mac).Distinct().ToList();
        var extra = p.Nics.Select(n => LocalMachine.Broadcast(n.Ip, n.Prefix))
            .Where(b => b != null).Cast<IPAddress>().Distinct().ToList();
        _ = Task.Run(() =>
        {
            int sent = WakeOnLan.Send(macs, extra);
            Log($"lanpower: wake {p.Name} ({string.Join(", ", macs)}): {sent} packets");
        });
        RaiseChanged();
        return true;
    }

    // ------------------------------------------------------------------ receiving

    private async Task ReceiveLoop(UdpClient sock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await sock.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }
            try { Handle(r.Buffer, r.RemoteEndPoint); }
            catch (Exception e) { Log("lanpower: bad packet from " + r.RemoteEndPoint + ": " + e.Message); }
        }
    }

    private void Handle(byte[] buffer, IPEndPoint from)
    {
        byte[] key;
        lock (_gate) key = _key;
        var m = Wire.Open(buffer, key, out bool trusted);
        if (m == null || m.From == SelfId) return;        // not ours, or our own broadcast echoed back
        switch (m.Type)
        {
            case Msg.Hello: OnHello(m, trusted, from); break;
            case Msg.Bye when trusted: OnBye(m); break;
            case Msg.Command: OnCommand(m, trusted, from); break;
            case Msg.Ack: OnAck(m, trusted); break;
        }
    }

    private void OnHello(Message m, bool trusted, IPEndPoint from)
    {
        var now = DateTime.UtcNow;
        bool structural = false;
        lock (_gate)
        {
            if (!_peers.TryGetValue(m.From, out var p))
            {
                // A PC we know under another id with the same adapter is the same PC
                // after a DreamTray reinstall: replace it rather than list it twice.
                if (trusted && m.Nics is { Count: > 0 } nics)
                {
                    var macs = nics.Select(n => n.Mac).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var old in _peers.Values.Where(o => o.Nics.Any(n => macs.Contains(n.Mac))).ToList())
                        _peers.Remove(old.Id);
                }
                p = new Peer { Id = m.From };
                _peers[m.From] = p;
                structural = true;
                Log($"lanpower: found {m.Name} at {from.Address}{(trusted ? "" : " (different key)")}");
            }

            string ip = from.Address.ToString();
            if (p.Ip != ip) { p.Ip = ip; structural = true; }
            p.LastSeenUtc = now;

            if (trusted || !p.Trusted)
            {
                // Signed with our key, or nothing better is known: take it all. An
                // unsigned hello never overwrites what a signed one said — that is
                // what keeps a stranger from redirecting a wake or renaming a PC.
                if (p.Trusted != trusted || p.Name != m.Name || p.AcceptsCommands != m.AcceptsCommands ||
                    !SameNics(p.Nics, m.Nics))
                    structural = true;
                p.Trusted = trusted;
                p.Name = string.IsNullOrWhiteSpace(m.Name) ? ip : m.Name;
                p.Nics = m.Nics ?? [];
                p.Caps = m.Caps ?? [];
                p.AcceptsCommands = m.AcceptsCommands;
                if (trusted) p.ClockOffsetMs = m.Time - Now();
            }
            else
            {
                // A PC we trusted now signs with another key: its key was changed.
                p.Trusted = false;
                structural = true;
            }
        }

        if (m.Query) SendTo(Seal(HelloMessage(query: false)), from);
        if (structural) RequestSave();
        RaiseChanged();
    }

    private static bool SameNics(List<NicInfo> a, List<NicInfo>? b) =>
        b != null && a.Count == b.Count &&
        a.Zip(b).All(x => x.First.Mac == x.Second.Mac && x.First.Ip == x.Second.Ip && x.First.Prefix == x.Second.Prefix);

    private void OnBye(Message m)
    {
        if (!PowerAction.IsKnown(m.Action)) return;
        lock (_gate)
        {
            if (!_peers.TryGetValue(m.From, out var p)) return;
            p.State = m.Action;
            p.StateUtc = DateTime.UtcNow;
        }
        RequestSave();
        RaiseChanged();
    }

    private void OnAck(Message m, bool trusted)
    {
        // An unsigned ack is believed only when it reports a failure: the far end
        // cannot sign with our key when the keys differ, and saying so is useful.
        if (!trusted && m.Ok) return;
        if (!trusted) m.Error ??= "it uses a different network key";
        TaskCompletionSource<Message>? tcs;
        lock (_gate) _pending.TryGetValue(m.Rid, out tcs);
        tcs?.TrySetResult(m);
    }

    private void OnCommand(Message m, bool trusted, IPEndPoint from)
    {
        if (m.To != SelfId) return;

        Message Reply(bool ok, string? error = null) =>
            new() { Type = Msg.Ack, From = SelfId, Name = SelfName, Time = Now(), Rid = m.Rid, Ok = ok, Error = error };

        if (!trusted)
        {
            Log($"lanpower: refused a command from {from.Address}: different network key");
            SendTo(Seal(Reply(false, "it uses a different network key")), from);
            return;
        }

        lock (_gate)
        {
            // A retry of a command already carried out: answer the same way again.
            if (_handled.TryGetValue((m.From, m.Rid), out var done))
            {
                SendTo(Wire.Seal(done.Ack, _key), from);
                return;
            }
        }

        Message ack;
        string? run = null;
        if (!AcceptCommands())
            ack = Reply(false, "that PC does not accept remote power commands (see its DreamTray settings)");
        else if (Math.Abs(m.Time - Now()) > ClockToleranceMs)
            ack = Reply(false, "the two PCs' clocks disagree by more than two minutes");
        else if (!PowerAction.IsKnown(m.Action))
            ack = Reply(false, "unknown action");
        else if (m.Action is PowerAction.Sleep or PowerAction.Hibernate && !_caps.Contains(m.Action))
            ack = Reply(false, m.Action == PowerAction.Sleep ? "that PC cannot sleep" : "hibernation is turned off on that PC");
        else
        {
            run = m.Action!;
            string? err = null;
            // Shutdown is started before answering, so a refusal (another user signed
            // in) reaches the sender. Sleep cannot be: SetSuspendState does not return
            // until the machine wakes up again.
            if (run is PowerAction.Shutdown or PowerAction.Restart)
                err = LocalMachine.BeginShutdown(run == PowerAction.Restart, ForceCloseApps());
            ack = err == null ? Reply(true) : Reply(false, err);
            if (err != null) run = null;
        }

        lock (_gate) _handled[(m.From, m.Rid)] = (DateTime.UtcNow, ack);
        SendTo(Seal(ack), from);
        string who = string.IsNullOrWhiteSpace(m.Name) ? from.Address.ToString() : m.Name;
        Log($"lanpower: {m.Action} requested by {who} ({from.Address}): {(ack.Ok ? "ok" : ack.Error)}");
        if (run == null) return;

        SendBye(run);
        string verb = run switch
        {
            PowerAction.Sleep => "putting this PC to sleep",
            PowerAction.Hibernate => "hibernating this PC",
            PowerAction.Restart => "restarting this PC",
            _ => "shutting down this PC",
        };
        Post(() => Notify("DreamTray", $"{who} is {verb}."));

        if (run is PowerAction.Sleep or PowerAction.Hibernate)
        {
            bool hibernate = run == PowerAction.Hibernate;
            _ = Task.Run(async () =>
            {
                // Let the ack and the goodbye leave the network adapter first.
                await Task.Delay(800).ConfigureAwait(false);
                if (LocalMachine.Suspend(hibernate) is { } err)
                    Log($"lanpower: {run} failed: {err}");
            });
        }
    }

    private void PruneHandled()
    {
        var cutoff = DateTime.UtcNow - HandledMemory;
        lock (_gate)
            foreach (var k in _handled.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                _handled.Remove(k);
    }

    // ------------------------------------------------------------------ system events

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            // Sleep started here rather than by a command: still tell the others.
            if (DateTime.UtcNow - _byeSentUtc > TimeSpan.FromSeconds(10)) SendBye(PowerAction.Sleep);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            // The adapter takes a few seconds to come back after a wake.
            _announceSoon?.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
            _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => { if (Running) Announce(query: true); });
        }
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        if (e.Reason == SessionEndReasons.SystemShutdown && DateTime.UtcNow - _byeSentUtc > TimeSpan.FromSeconds(10))
            SendBye(PowerAction.Shutdown);
    }

    private void OnAddressChanged(object? sender, EventArgs e) =>
        _announceSoon?.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);

    private void RefreshNics()
    {
        var nics = LocalMachine.Nics();
        lock (_gate) _nics = nics;
    }

    // ------------------------------------------------------------------ helpers

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private void RaiseChanged() => Post(() => Changed?.Invoke());

    private void RequestSave()
    {
        List<Peer> copy;
        lock (_gate) copy = _peers.Values.Select(p => p.Copy()).ToList();
        Post(() => Save(copy));
    }
}
