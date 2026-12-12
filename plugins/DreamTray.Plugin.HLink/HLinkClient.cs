using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// HLink protocol client (see HLink/docs/PROTOCOL.md). UI-agnostic: events are
/// delivered through <see cref="Post"/>, which the plugin points at the WPF
/// dispatcher.
///
/// Idle cost is zero by design: one UDP socket blocked in a receive, plus a timer
/// that only does work every minute. Subscriptions — the thing that makes devices
/// push changes — are held only while someone holds an <see cref="AcquireInterest"/>
/// handle, i.e. while a widget is on screen. Opening the panel subscribes and every
/// device answers with its full state within a few tens of milliseconds.
/// </summary>
internal sealed class HLinkClient : IDisposable
{
    public const int Port = 4747;
    private const int LeaseSeconds = 90;
    private static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan DiscoverEvery = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Dictionary<string, HDevice> _devices = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Pending> _pending = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private UdpClient? _sock;
    private CancellationTokenSource? _cts;
    private Timer? _timer;
    private int _interest;
    private uint _rid = (uint)Random.Shared.Next(1, int.MaxValue);
    private DateTime _lastDiscover = DateTime.MinValue;

    public string ClientId { get; } = "dreamtray-" + Environment.MachineName.ToLowerInvariant();
    /// <summary>Access key for writes, when the devices have one configured.</summary>
    public string? Key { get; set; }
    /// <summary>Extra addresses to probe (devices on another subnet, broadcast blocked).</summary>
    public IReadOnlyList<string> ManualHosts { get; set; } = [];
    /// <summary>Runs an event callback; the plugin sets this to the UI dispatcher.</summary>
    public Action<Action> Post { get; set; } = a => a();
    public Action<string>? Log { get; set; }

    /// <summary>A device appeared, went on/offline, was renamed or got a new schema.</summary>
    public event Action<HDevice>? DeviceChanged;
    /// <summary>Property values changed (paths listed).</summary>
    public event Action<HDevice, IReadOnlyList<string>>? ValuesChanged;

    public bool Running => _sock != null;

    public IReadOnlyList<HDevice> Devices
    {
        get
        {
            lock (_gate)
                return _devices.Values
                    .OrderBy(d => d.Room, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
        }
    }

    public HDevice? Find(string id)
    {
        lock (_gate) return _devices.GetValueOrDefault(id);
    }

    // ------------------------------------------------------------------ lifecycle

    public void Start()
    {
        if (_sock != null) return;
        var sock = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        // Without this, an ICMP "port unreachable" from a device that just rebooted
        // turns the next ReceiveAsync into a SocketException (WSAECONNRESET).
        const int SIO_UDP_CONNRESET = -1744830452;
        try { sock.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { /* not Windows */ }
        sock.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        _sock = sock;
        _cts = new CancellationTokenSource();
        _ = ReceiveLoop(sock, _cts.Token);
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        Discover();
    }

    public void Stop()
    {
        if (_sock == null) return;
        UnsubscribeAll();
        _timer?.Dispose();
        _timer = null;
        _cts?.Cancel();
        _sock.Dispose();
        _sock = null;
        lock (_gate)
        {
            foreach (var p in _pending.Values) p.Tcs.TrySetResult(SetResult.Fail("stopped"));
            _pending.Clear();
        }
    }

    public void Dispose()
    {
        Stop();
        _http.Dispose();
    }

    /// <summary>
    /// Hold while values must be live (a widget is visible). The first holder
    /// subscribes to every device; the last one to leave unsubscribes.
    /// </summary>
    public IDisposable AcquireInterest()
    {
        if (Interlocked.Increment(ref _interest) == 1)
        {
            if (DateTime.UtcNow - _lastDiscover > TimeSpan.FromSeconds(20)) Discover();
            foreach (var d in Devices) Subscribe(d);
        }
        return new Releaser(this);
    }

    private sealed class Releaser(HLinkClient c) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0 && Interlocked.Decrement(ref c._interest) == 0)
                c.UnsubscribeAll();
        }
    }

    // ------------------------------------------------------------------ sending

    public void Discover()
    {
        _lastDiscover = DateTime.UtcNow;
        byte[] msg = Json(w => { w.WriteString("t", "discover"); w.WriteString("id", ClientId); });
        foreach (var addr in BroadcastAddresses()) SendTo(msg, new IPEndPoint(addr, Port));
        foreach (var host in ManualHosts)
            if (IPAddress.TryParse(host.Trim(), out var ip)) SendTo(msg, new IPEndPoint(ip, Port));
    }

    private void Subscribe(HDevice d)
    {
        if (d.Ip == null) return;
        d.LastSub = DateTime.UtcNow;
        SendTo(Json(w =>
        {
            w.WriteString("t", "sub");
            w.WriteNumber("lease", LeaseSeconds);
            w.WriteString("cid", ClientId);
            To(w, d);
        }), d.EndPoint!);
    }

    private void RequestState(HDevice d)
    {
        if (d.Ip == null || DateTime.UtcNow - d.LastGet < TimeSpan.FromSeconds(1)) return;
        d.LastGet = DateTime.UtcNow;
        SendTo(Json(w => { w.WriteString("t", "get"); To(w, d); }), d.EndPoint!);
    }

    private void UnsubscribeAll()
    {
        foreach (var d in Devices)
        {
            if (d.Ip == null || d.LastSub == DateTime.MinValue) continue;
            d.LastSub = DateTime.MinValue;
            SendTo(Json(w => { w.WriteString("t", "unsub"); To(w, d); }), d.EndPoint!);
        }
    }

    /// <summary>Writes one property. Retries over UDP; resolves with the device's ack.</summary>
    public Task<SetResult> SetAsync(HDevice d, string path, object? value) =>
        Request(d, w =>
        {
            w.WriteString("t", "set");
            w.WritePropertyName("p");
            w.WriteStartObject();
            w.WritePropertyName(path);
            WriteValue(w, value);
            w.WriteEndObject();
        });

    public Task<SetResult> RunAsync(HDevice d, string ruleId) =>
        Request(d, w => { w.WriteString("t", "run"); w.WriteString("rule", ruleId); });

    private Task<SetResult> Request(HDevice d, Action<Utf8JsonWriter> body)
    {
        if (d.Ip == null || _sock == null) return Task.FromResult(SetResult.Fail("offline"));
        uint rid;
        lock (_gate) { rid = ++_rid; if (rid == 0) rid = ++_rid; }
        byte[] msg = Json(w =>
        {
            body(w);
            To(w, d);
            w.WriteNumber("rid", rid);
            if (!string.IsNullOrEmpty(Key)) w.WriteString("k", Key);
        });
        var p = new Pending(new TaskCompletionSource<SetResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate) _pending[rid] = p;
        var ep = d.EndPoint!;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 3 && !p.Tcs.Task.IsCompleted; i++)
            {
                SendTo(msg, ep);
                await Task.WhenAny(p.Tcs.Task, Task.Delay(i == 2 ? 600 : 150)).ConfigureAwait(false);
            }
            lock (_gate) _pending.Remove(rid);
            p.Tcs.TrySetResult(SetResult.Fail("timeout"));
        });
        return p.Tcs.Task;
    }

    private void SendTo(byte[] msg, IPEndPoint ep)
    {
        try { _sock?.Send(msg, msg.Length, ep); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ HTTP

    public async Task<JsonDocument?> GetJsonAsync(HDevice d, string path)
    {
        if (d.Ip == null) return null;
        try
        {
            using var r = await _http.GetAsync(d.HttpBase + path).ConfigureAwait(false);
            await using var s = await r.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return await JsonDocument.ParseAsync(s).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log?.Invoke($"hlink: GET {d.Id}{path}: {e.Message}");
            return null;
        }
    }

    /// <summary>POSTs a JSON body; returns (ok, error message).</summary>
    public async Task<(bool Ok, string? Error)> PostJsonAsync(HDevice d, string path, string json)
    {
        if (d.Ip == null) return (false, "offline");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, d.HttpBase + path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrEmpty(Key)) req.Headers.Add("X-HLink-Key", Key);
            using var r = await _http.SendAsync(req).ConfigureAwait(false);
            string text = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            bool ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            string? err = doc.RootElement.TryGetProperty("err", out var e) ? e.GetString() : null;
            return (ok, ok ? null : err ?? $"HTTP {(int)r.StatusCode}");
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    public async Task<string?> GetTextAsync(HDevice d, string path)
    {
        if (d.Ip == null) return null;
        try { return await _http.GetStringAsync(d.HttpBase + path).ConfigureAwait(false); }
        catch { return null; }
    }

    private async Task FetchSchema(HDevice d)
    {
        if (d.SchemaLoading) return;
        d.SchemaLoading = true;
        try
        {
            using var doc = await GetJsonAsync(d, "/hlink").ConfigureAwait(false);
            if (doc == null) return;
            var root = doc.RootElement;
            var schema = HSchema.Parse(root);
            var changed = new List<string>();
            lock (_gate)
            {
                d.Schema = schema;
                d.SchemaRev = root.TryGetProperty("rev", out var rv) ? rv.GetUInt32() : 0;
                uint boot = root.TryGetProperty("boot", out var b) ? b.GetUInt32() : 0;
                uint seq = root.TryGetProperty("seq", out var s) ? s.GetUInt32() : 0;
                // The description carries a state snapshot: take it unless live
                // events have already moved past it.
                if (root.TryGetProperty("state", out var st) && (d.Boot == 0 || (boot == d.Boot && (!d.HasSeq || (int)(seq - d.Seq) >= 0))))
                {
                    d.Boot = boot;
                    d.Seq = seq;
                    d.HasSeq = true;
                    foreach (var kv in st.EnumerateObject())
                        if (d.SetValue(kv.Name, HValue.From(kv.Value))) changed.Add(kv.Name);
                }
            }
            Post(() => DeviceChanged?.Invoke(d));
            if (changed.Count > 0) Post(() => ValuesChanged?.Invoke(d, changed));
        }
        catch (Exception e)
        {
            Log?.Invoke($"hlink: schema {d.Id}: {e.Message}");
        }
        finally
        {
            d.SchemaLoading = false;
        }
    }

    // ------------------------------------------------------------------ receiving

    private async Task ReceiveLoop(UdpClient sock, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await sock.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            try { Handle(r.Buffer, r.RemoteEndPoint); }
            catch (Exception e) { Log?.Invoke($"hlink: bad packet from {r.RemoteEndPoint}: {e.Message}"); }
        }
    }

    private void Handle(byte[] buf, IPEndPoint from)
    {
        using var doc = JsonDocument.Parse(buf);
        var m = doc.RootElement;
        string t = Str(m, "t");
        switch (t)
        {
            case "hello": OnHello(m, from); break;
            case "state": OnState(m, from, isEv: false); break;
            case "ev": OnState(m, from, isEv: true); break;
            case "ack": OnAck(m); break;
            case "bye": OnBye(m); break;
        }
    }

    private static void To(Utf8JsonWriter w, HDevice d)
    {
        if (d.Via != null) w.WriteString("to", d.Id);
    }

    /// <param name="via">For hellos: the bridge it came through ("" = the device itself).
    /// Null for other messages, which never change how a device is reached.</param>
    private HDevice Upsert(string id, IPEndPoint from, string? via, out bool added)
    {
        lock (_gate)
        {
            added = !_devices.TryGetValue(id, out var d);
            if (d == null) _devices[id] = d = new HDevice(id, _gate);
            var now = DateTime.UtcNow;
            if (via == "")
            {
                // The device on the LAN itself: always the preferred path.
                d.Via = null;
                d.LastDirect = now;
                d.Ip = from.Address;
                d.UdpPort = from.Port;
            }
            else if (via != null)
            {
                // Through a bridge: only when it has not answered directly lately,
                // and stay with one bridge while it keeps announcing.
                bool directAlive = now - d.LastDirect < OfflineAfter;
                if (!directAlive && (d.Via == null || d.Via == via || now - d.LastSeen > OfflineAfter))
                {
                    d.Via = via;
                    d.Ip = from.Address;
                    d.UdpPort = from.Port;
                }
            }
            else if (d.Ip == null)
            {
                d.Ip = from.Address;
                d.UdpPort = from.Port;
            }
            d.LastSeen = now;
            return d;
        }
    }

    private void OnHello(JsonElement m, IPEndPoint from)
    {
        string id = Str(m, "id");
        if (id.Length == 0) return;
        string via = Str(m, "via");
        bool wasVia = Find(id)?.Via != null;
        var d = Upsert(id, from, via, out bool added);
        bool notify = added || wasVia != (d.Via != null), resub = false, schema = false;
        lock (_gate)
        {
            uint boot = U32(m, "boot"), rev = U32(m, "rev"), seq = U32(m, "seq");
            string name = Str(m, "name"), room = Str(m, "room");
            notify |= !d.Online || name != d.Name || room != d.Room;
            d.Online = true;
            d.Name = name.Length > 0 ? name : id;
            d.Room = room;
            d.Fw = Str(m, "fw");
            d.Version = m.TryGetProperty("v", out var v) ? v.GetInt32() : 1;
            d.HttpPort = m.TryGetProperty("http", out var h) ? h.GetInt32() : 80;
            if (d.Boot != 0 && boot != d.Boot)
            {
                d.ClearValues();
                d.HasSeq = false;
                resub = true;
            }
            else if (d.HasSeq && (int)(seq - d.Seq) > 0 && _interest > 0)
            {
                RequestState(d);                        // an event went missing
            }
            d.Boot = boot;
            d.Rev = rev;
            schema = d.Schema == null || d.SchemaRev != rev;
        }
        if (_interest > 0 && (resub || DateTime.UtcNow - d.LastSub > RenewEvery)) Subscribe(d);
        if (schema) _ = FetchSchema(d);
        if (notify) Post(() => DeviceChanged?.Invoke(d));
    }

    private void OnState(JsonElement m, IPEndPoint from, bool isEv)
    {
        string id = Str(m, "id");
        if (id.Length == 0) return;
        var d = Upsert(id, from, null, out bool added);
        var changed = new List<string>();
        bool cameOnline;
        lock (_gate)
        {
            cameOnline = !d.Online;
            d.Online = true;
            uint boot = U32(m, "boot"), seq = U32(m, "seq");
            if (d.Boot != boot)
            {
                d.Boot = boot;
                d.HasSeq = false;
                d.ClearValues();
                if (isEv) RequestState(d);
            }
            if (isEv && d.HasSeq)
            {
                if ((int)(seq - d.Seq) <= 0) return;                 // duplicate / stale
                if (seq != d.Seq + 1) RequestState(d);                // gap: resync
            }
            else if (!isEv && d.HasSeq && (int)(seq - d.Seq) < 0)
            {
                return;                                               // older than what we hold
            }
            d.Seq = seq;
            d.HasSeq = true;
            if (m.TryGetProperty("p", out var p) && p.ValueKind == JsonValueKind.Object)
                foreach (var kv in p.EnumerateObject())
                    if (d.SetValue(kv.Name, HValue.From(kv.Value))) changed.Add(kv.Name);
        }
        if (added || d.Schema == null) _ = FetchSchema(d);
        if (cameOnline || added) Post(() => DeviceChanged?.Invoke(d));
        if (changed.Count > 0) Post(() => ValuesChanged?.Invoke(d, changed));
    }

    private void OnAck(JsonElement m)
    {
        uint rid = U32(m, "rid");
        Pending? p;
        lock (_gate)
        {
            if (!_pending.Remove(rid, out p)) return;
        }
        bool ok = m.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
        p.Tcs.TrySetResult(ok ? SetResult.Success : SetResult.Fail(Str(m, "err") is { Length: > 0 } e ? e : "error"));
    }

    private void OnBye(JsonElement m)
    {
        var d = Find(Str(m, "id"));
        if (d == null) return;
        lock (_gate) d.Online = false;
        Post(() => DeviceChanged?.Invoke(d));
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        foreach (var d in Devices)
        {
            bool wentOffline = false;
            lock (_gate)
            {
                if (d.Online && now - d.LastSeen > OfflineAfter) { d.Online = false; wentOffline = true; }
            }
            if (wentOffline) Post(() => DeviceChanged?.Invoke(d));
            if (_interest > 0 && now - d.LastSub >= RenewEvery) Subscribe(d);
        }
        if (now - _lastDiscover >= DiscoverEvery) Discover();
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Pending(TaskCompletionSource<SetResult> Tcs);

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static uint U32(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var u) ? u : 0;

    private static byte[] Json(Action<Utf8JsonWriter> body)
    {
        var buf = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return buf.WrittenSpan.ToArray();
    }

    private static void WriteValue(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case bool b: w.WriteBooleanValue(b); break;
            case string s: w.WriteStringValue(s); break;
            case int i: w.WriteNumberValue(i); break;
            case long l: w.WriteNumberValue(l); break;
            case double dbl: w.WriteNumberValue(dbl); break;
            case float f: w.WriteNumberValue(f); break;
            default: w.WriteStringValue(v.ToString()); break;
        }
    }

    /// <summary>
    /// Directed broadcast of every up, non-tunnel IPv4 interface. Sending only to
    /// 255.255.255.255 is not enough: it leaves through the default route, which on
    /// a PC with a full-tunnel VPN is the VPN, never the home LAN.
    /// </summary>
    internal static IEnumerable<IPAddress> BroadcastAddresses()
    {
        var seen = new HashSet<IPAddress>();
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch { nics = []; }
        foreach (var ni in nics)
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceProperties props;
            try { props = ni.GetIPProperties(); } catch { continue; }
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                int prefix = ua.PrefixLength;
                if (prefix <= 0 || prefix >= 31) continue;          // point-to-point VPN links
                uint ip = BinaryPrimitives.ReadUInt32BigEndian(ua.Address.GetAddressBytes());
                uint mask = uint.MaxValue << (32 - prefix);
                var bytes = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bytes, ip | ~mask);
                var b = new IPAddress(bytes);
                if (seen.Add(b)) yield return b;
            }
        }
        if (seen.Add(IPAddress.Broadcast)) yield return IPAddress.Broadcast;
    }
}

internal readonly record struct SetResult(bool Ok, string? Error)
{
    public static readonly SetResult Success = new(true, null);
    public static SetResult Fail(string err) => new(false, err);
}
