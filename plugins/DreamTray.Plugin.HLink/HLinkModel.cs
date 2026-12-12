using System.Globalization;
using System.Net;
using System.Text.Json;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// One HLink device as this PC sees it. Fields are written by the client's receive
/// thread under the shared gate; UI code reads values through <see cref="Get"/>,
/// which takes the same lock.
/// </summary>
internal sealed class HDevice(string id, object gate)
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    public string Id { get; } = id;
    public string Name { get; set; } = id;
    public string Room { get; set; } = "";
    public string Fw { get; set; } = "";
    public int Version { get; set; } = 1;
    public IPAddress? Ip { get; set; }
    public int UdpPort { get; set; } = HLinkClient.Port;
    public int HttpPort { get; set; } = 80;
    public uint Boot { get; set; }
    public uint Seq { get; set; }
    public bool HasSeq { get; set; }
    public uint Rev { get; set; }
    public uint SchemaRev { get; set; }
    public bool Online { get; set; }
    public DateTime LastSeen { get; set; }
    public DateTime LastSub { get; set; } = DateTime.MinValue;
    public DateTime LastGet { get; set; } = DateTime.MinValue;
    public volatile bool SchemaLoading;
    public HSchema? Schema { get; set; }

    public bool Compatible => Version == 1;
    /// <summary>
    /// Id of the bridge this device is reached through (it talks ESP-NOW only, or
    /// its own LAN path is gone), or null when it answers on the LAN itself. With a
    /// bridge, Ip/UdpPort/HttpPort are the bridge's: UDP messages carry "to" and
    /// HTTP goes to /hlink/dev/&lt;id&gt;/… on the bridge.
    /// </summary>
    public string? Via { get; set; }
    public DateTime LastDirect { get; set; } = DateTime.MinValue;

    public IPEndPoint? EndPoint => Ip == null ? null : new IPEndPoint(Ip, UdpPort);
    public string HttpBase => Via == null ? $"http://{Ip}:{HttpPort}" : $"http://{Ip}:{HttpPort}/hlink/dev/{Id}";
    /// <summary>A device with no nodes (the E-INK panel) has nothing to control.</summary>
    public bool HasControls => Schema == null || Schema.Nodes.Count > 0;
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    public object? Get(string path)
    {
        lock (gate) return _values.GetValueOrDefault(path);
    }

    /// <summary>Caller holds the gate. Returns true when the value changed.</summary>
    internal bool SetValue(string path, object? v)
    {
        if (_values.TryGetValue(path, out var old) && Equals(old, v)) return false;
        _values[path] = v;
        return true;
    }

    internal void ClearValues() => _values.Clear();
}

internal sealed class HSchema
{
    public List<HNodeInfo> Nodes { get; } = [];

    public static HSchema Parse(JsonElement root)
    {
        var s = new HSchema();
        if (!root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array) return s;
        foreach (var n in nodes.EnumerateArray())
        {
            var node = new HNodeInfo(Str(n, "id"), Str(n, "kind"), Str(n, "name"));
            if (n.TryGetProperty("props", out var props) && props.ValueKind == JsonValueKind.Array)
                foreach (var p in props.EnumerateArray()) node.Props.Add(HPropInfo.Parse(node.Id, p));
            s.Nodes.Add(node);
        }
        return s;
    }

    internal static string Str(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    internal static double? Num(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}

internal sealed class HNodeInfo(string id, string kind, string name)
{
    public string Id { get; } = id;
    public string Kind { get; } = kind;
    public string Name { get; } = string.IsNullOrEmpty(name) ? id : name;
    public List<HPropInfo> Props { get; } = [];

    /// <summary>The node's main on/off switch, if it has one.</summary>
    public HPropInfo? Power =>
        Props.FirstOrDefault(p => p.Type == "bool" && p.Writable && p.Role == "power")
        ?? Props.FirstOrDefault(p => p.Type == "bool" && p.Writable && p.Id == "on");
}

internal readonly record struct PerRange(double Min, double Max, string? Role);

internal sealed class HPropInfo
{
    public string NodeId { get; private init; } = "";
    public string Id { get; private init; } = "";
    public string Path => NodeId + "/" + Id;
    public string Type { get; private init; } = "";
    public bool Writable { get; private init; }
    public string? Name { get; private init; }
    public string? Role { get; private init; }
    public string? Unit { get; private init; }
    public double? Min { get; private init; }
    public double? Max { get; private init; }
    public double? Step { get; private init; }
    public int? Decimals { get; private init; }
    public string[] Values { get; private init; } = [];
    /// <summary>For enums: per value, ranges of sibling properties (by prop id).</summary>
    public List<Dictionary<string, PerRange>>? Per { get; private init; }

    public string Label => string.IsNullOrEmpty(Name) ? Id : Name!;
    public bool IsNumeric => Type is "int" or "float";

    public static HPropInfo Parse(string nodeId, JsonElement p)
    {
        List<Dictionary<string, PerRange>>? per = null;
        if (p.TryGetProperty("per", out var perEl) && perEl.ValueKind == JsonValueKind.Array)
        {
            per = [];
            foreach (var entry in perEl.EnumerateArray())
            {
                var map = new Dictionary<string, PerRange>(StringComparer.Ordinal);
                if (entry.ValueKind == JsonValueKind.Object)
                    foreach (var kv in entry.EnumerateObject())
                    {
                        var a = kv.Value;
                        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < 2) continue;
                        string? role = a.GetArrayLength() > 2 && a[2].ValueKind == JsonValueKind.String ? a[2].GetString() : null;
                        map[kv.Name] = new PerRange(a[0].GetDouble(), a[1].GetDouble(), role);
                    }
                per.Add(map);
            }
        }
        string[] values = [];
        if (p.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Array)
            values = vals.EnumerateArray().Select(v => v.GetString() ?? "").ToArray();

        return new HPropInfo
        {
            NodeId = nodeId,
            Id = HSchema.Str(p, "id"),
            Type = HSchema.Str(p, "type"),
            Writable = p.TryGetProperty("rw", out var rw) && rw.ValueKind == JsonValueKind.True,
            Name = NullIfEmpty(HSchema.Str(p, "name")),
            Role = NullIfEmpty(HSchema.Str(p, "role")),
            Unit = NullIfEmpty(HSchema.Str(p, "unit")),
            Min = HSchema.Num(p, "min"),
            Max = HSchema.Num(p, "max"),
            Step = HSchema.Num(p, "step"),
            Decimals = HSchema.Num(p, "dec") is double d ? (int)d : null,
            Values = values,
            Per = per,
        };
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    /// <summary>Human-readable value, for read-only rows.</summary>
    public string Format(object? v)
    {
        if (v == null) return "—";
        string text = v switch
        {
            bool b => b ? "вкл" : "выкл",
            long l when Type == "enum" => l >= 0 && l < Values.Length ? Values[l] : l.ToString(CultureInfo.CurrentCulture),
            long l when Type == "color" => $"#{l:X6}",
            long l => l.ToString(CultureInfo.CurrentCulture),
            double dbl => Decimals is int dec ? dbl.ToString("F" + dec, CultureInfo.CurrentCulture) : dbl.ToString("0.###", CultureInfo.CurrentCulture),
            _ => v.ToString() ?? "",
        };
        return Unit != null && v is long or double ? $"{text} {Unit}" : text;
    }
}

internal static class HValue
{
    /// <summary>JSON → bool / long / double / string / null.</summary>
    public static object? From(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.TryGetInt64(out var l) ? (object)l : e.GetDouble(),   // cast: a bare ?: would widen long to double
        JsonValueKind.String => e.GetString(),
        _ => null,
    };

    public static double AsDouble(object? v) => v switch
    {
        bool b => b ? 1 : 0,
        long l => l,
        double d => d,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0,
    };

    public static bool AsBool(object? v) => v switch
    {
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        _ => false,
    };
}
