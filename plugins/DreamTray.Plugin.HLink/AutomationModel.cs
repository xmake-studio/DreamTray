using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// Scenes ("снапшоты") and automations as the editors see them, plus their
/// canonical JSON (HLink/docs/PROTOCOL.md §10). The user never sees the JSON:
/// every form maps to one fixed shape, so anything the editors write they can
/// read back.
/// </summary>
internal sealed class SceneItem
{
    public string Dev { get; set; } = "";
    public string Prop { get; set; } = "";
    public object? Val { get; set; }
}

/// <summary>What switching a scene off does.</summary>
internal enum SceneOff
{
    Restore,   // "restore": put back the values from before it was switched on
    Lights,    // "off": switch off the lights it switched on
    None,      // "none": one-shot — it is only applied, never "on", shown as a button
}

internal sealed class SceneDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public SceneOff Off { get; set; }
    public bool OneShot => Off == SceneOff.None;
    public bool Active { get; set; }
    public List<SceneItem> Items { get; } = [];

    public static List<SceneDef> ParseList(JsonElement arr, string hostId)
    {
        var list = new List<SceneDef>();
        if (arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            var s = new SceneDef
            {
                Id = HSchema.Str(e, "id"),
                Name = HSchema.Str(e, "name"),
                Off = HSchema.Str(e, "off") switch { "off" => SceneOff.Lights, "none" => SceneOff.None, _ => SceneOff.Restore },
                Active = e.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True,
            };
            if (e.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var it in items.EnumerateArray())
                {
                    string dev = HSchema.Str(it, "dev");
                    s.Items.Add(new SceneItem
                    {
                        Dev = dev.Length == 0 ? hostId : dev,
                        Prop = HSchema.Str(it, "prop"),
                        Val = it.TryGetProperty("val", out var v) ? HValue.From(v) : null,
                    });
                }
            list.Add(s);
        }
        return list;
    }

    public static string ToJson(IEnumerable<SceneDef> scenes) => Json.Write(new JsonArray(scenes.Select(s => s.ToNode()).ToArray()));

    public JsonNode ToNode()
    {
        var s = this;
        return new JsonObject
        {
            ["id"] = s.Id,
            ["name"] = s.Name,
            ["off"] = s.Off switch { SceneOff.Lights => "off", SceneOff.None => "none", _ => "restore" },
            ["items"] = new JsonArray(s.Items.Select(i => (JsonNode)new JsonObject
            {
                ["dev"] = i.Dev,
                ["prop"] = i.Prop,
                ["val"] = Json.Node(i.Val),
            }).ToArray()),
        };
    }

    public static string NewId(IEnumerable<string> taken, char prefix)
    {
        const string abc = "abcdefghijklmnopqrstuvwxyz0123456789";
        var used = taken.ToHashSet();
        while (true)
        {
            var id = prefix + new string(Enumerable.Range(0, 5).Select(_ => abc[Random.Shared.Next(abc.Length)]).ToArray());
            if (!used.Contains(id)) return id;
        }
    }
}

/// <summary>Reference to a property of some device, for triggers, conditions and actions.</summary>
internal sealed class PropRef
{
    public string Dev { get; set; } = "";
    public string Prop { get; set; } = "";
    public string Op { get; set; } = "==";
    public object? Val { get; set; }
}

internal enum TriggerKind { Time, Value, Changed }
internal enum ActionKind { SceneOn, SceneOff, SceneToggle, SetProp }

internal sealed class RuleAction
{
    public ActionKind Kind { get; set; } = ActionKind.SceneOn;
    public string SceneId { get; set; } = "";
    public PropRef Target { get; set; } = new();     // for SetProp: Dev/Prop/Val
}

internal sealed class RuleDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public TriggerKind Trigger { get; set; } = TriggerKind.Time;
    public int AtMinutes { get; set; } = 9 * 60;
    public bool[] Days { get; } = [true, true, true, true, true, true, true];   // Mon..Sun
    public PropRef When { get; set; } = new();
    public (int From, int To)? TimeWindow { get; set; }
    public PropRef? IfProp { get; set; }
    public List<RuleAction> Actions { get; } = [];
    public int CooldownSeconds { get; set; }

    /// <summary>Original JSON for rules the forms can't represent; kept verbatim.</summary>
    public string? Raw { get; private set; }
    public bool Editable => Raw == null;

    public static List<RuleDef> ParseList(JsonElement arr, string hostId)
    {
        var list = new List<RuleDef>();
        if (arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            var r = TryParse(e, hostId);
            if (r == null)
            {
                r = new RuleDef { Id = HSchema.Str(e, "id"), Name = HSchema.Str(e, "name"), Raw = e.GetRawText() };
                r.Enabled = !(e.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.False);
            }
            list.Add(r);
        }
        return list;
    }

    private static readonly HashSet<string> Known = ["id", "name", "en", "when", "if", "do", "cooldown"];
    private static readonly HashSet<string> Ops = ["==", "!=", ">", "<", ">=", "<="];

    private static RuleDef? TryParse(JsonElement e, string hostId)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject()) if (!Known.Contains(p.Name)) return null;
        var r = new RuleDef { Id = HSchema.Str(e, "id"), Name = HSchema.Str(e, "name") };
        r.Enabled = !(e.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.False);
        if (e.TryGetProperty("cooldown", out var cd) && cd.ValueKind == JsonValueKind.Number) r.CooldownSeconds = cd.GetInt32();

        if (!e.TryGetProperty("when", out var w) || w.ValueKind != JsonValueKind.Object) return null;
        if (w.TryGetProperty("at", out var at))
        {
            if (!TryHhmm(at.GetString(), out int m)) return null;
            r.Trigger = TriggerKind.Time;
            r.AtMinutes = m;
            string days = HSchema.Str(w, "days");
            if (days.Length == 0) days = "1234567";
            for (int i = 0; i < 7; i++) r.Days[i] = days.Contains((char)('1' + i));
        }
        else
        {
            var pr = ReadRef(w, hostId);
            if (pr == null) return null;
            if (pr.Op == "changed") r.Trigger = TriggerKind.Changed;
            else if (Ops.Contains(pr.Op) && pr.Val != null) r.Trigger = TriggerKind.Value;
            else return null;
            r.When = pr;
        }

        if (e.TryGetProperty("if", out var conds))
        {
            if (conds.ValueKind != JsonValueKind.Array) return null;
            foreach (var c in conds.EnumerateArray())
            {
                if (c.TryGetProperty("time", out var t))
                {
                    if (r.TimeWindow != null || t.ValueKind != JsonValueKind.Array || t.GetArrayLength() != 2) return null;
                    if (!TryHhmm(t[0].GetString(), out int a) || !TryHhmm(t[1].GetString(), out int b)) return null;
                    r.TimeWindow = (a, b);
                }
                else
                {
                    var pr = ReadRef(c, hostId);
                    if (pr == null || r.IfProp != null || !Ops.Contains(pr.Op) || pr.Val == null) return null;
                    r.IfProp = pr;
                }
            }
        }

        if (!e.TryGetProperty("do", out var acts) || acts.ValueKind != JsonValueKind.Array || acts.GetArrayLength() == 0) return null;
        foreach (var a in acts.EnumerateArray())
        {
            string dev = HSchema.Str(a, "dev");
            string prop = HSchema.Str(a, "prop");
            if (prop.Length == 0) return null;
            object? val = a.TryGetProperty("val", out var v) ? HValue.From(v) : true;
            if ((dev.Length == 0 || dev == hostId) && prop.StartsWith("scenes/", StringComparison.Ordinal))
            {
                var kind = val switch
                {
                    true => ActionKind.SceneOn,
                    false => ActionKind.SceneOff,
                    "toggle" => ActionKind.SceneToggle,
                    _ => (ActionKind?)null,
                };
                if (kind == null) return null;
                r.Actions.Add(new RuleAction { Kind = kind.Value, SceneId = prop["scenes/".Length..] });
            }
            else
            {
                r.Actions.Add(new RuleAction
                {
                    Kind = ActionKind.SetProp,
                    Target = new PropRef { Dev = dev.Length == 0 ? hostId : dev, Prop = prop, Val = val },
                });
            }
        }
        return r;
    }

    private static PropRef? ReadRef(JsonElement e, string hostId)
    {
        string prop = HSchema.Str(e, "prop");
        if (prop.Length == 0) return null;
        string dev = HSchema.Str(e, "dev");
        return new PropRef
        {
            Dev = dev.Length == 0 ? hostId : dev,
            Prop = prop,
            Op = HSchema.Str(e, "op") is { Length: > 0 } op ? op : "==",
            Val = e.TryGetProperty("val", out var v) ? HValue.From(v) : null,
        };
    }

    public JsonNode ToNode()
    {
        if (Raw != null)
        {
            var raw = JsonNode.Parse(Raw)!;
            raw["en"] = Enabled;       // the list switch works for any rule
            return raw;
        }
        var o = new JsonObject { ["id"] = Id, ["name"] = Name, ["en"] = Enabled };
        if (Trigger == TriggerKind.Time)
        {
            string days = string.Concat(Enumerable.Range(0, 7).Where(i => Days[i]).Select(i => (char)('1' + i)));
            o["when"] = new JsonObject { ["at"] = Hhmm(AtMinutes), ["days"] = days };
        }
        else
        {
            var w = new JsonObject { ["dev"] = When.Dev, ["prop"] = When.Prop, ["op"] = Trigger == TriggerKind.Changed ? "changed" : When.Op };
            if (Trigger == TriggerKind.Value) w["val"] = Json.Node(When.Val);
            o["when"] = w;
        }
        var conds = new JsonArray();
        if (TimeWindow is { } tw) conds.Add(new JsonObject { ["time"] = new JsonArray(Hhmm(tw.From), Hhmm(tw.To)) });
        if (IfProp != null)
            conds.Add(new JsonObject { ["dev"] = IfProp.Dev, ["prop"] = IfProp.Prop, ["op"] = IfProp.Op, ["val"] = Json.Node(IfProp.Val) });
        if (conds.Count > 0) o["if"] = conds;
        o["do"] = new JsonArray(Actions.Select(a => (JsonNode)(a.Kind == ActionKind.SetProp
            ? new JsonObject { ["dev"] = a.Target.Dev, ["prop"] = a.Target.Prop, ["val"] = Json.Node(a.Target.Val) }
            : new JsonObject
            {
                ["prop"] = "scenes/" + a.SceneId,
                ["val"] = a.Kind switch { ActionKind.SceneOn => true, ActionKind.SceneOff => false, _ => (JsonNode)"toggle" },
            })).ToArray());
        if (CooldownSeconds > 0) o["cooldown"] = CooldownSeconds;
        return o;
    }

    public static string ToJson(IEnumerable<RuleDef> rules) => Json.Write(new JsonArray(rules.Select(r => r.ToNode()).ToArray()));

    public static string Hhmm(int m) => $"{m / 60:00}:{m % 60:00}";

    public static bool TryHhmm(string? s, out int minutes)
    {
        minutes = 0;
        if (s == null) return false;
        var parts = s.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int h) || !int.TryParse(parts[1], out int m)) return false;
        if (h < 0 || h > 23 || m < 0 || m > 59) return false;
        minutes = h * 60 + m;
        return true;
    }
}

internal static class Json
{
    /// <summary>
    /// Body for the host's merge-by-id update: only these entries change, so a
    /// list that is out of date here can never wipe what another client saved.
    /// </summary>
    public static string Put(JsonNode entry) => Write(new JsonObject { ["put"] = new JsonArray(entry) });
    public static string Del(string id) => Write(new JsonObject { ["del"] = new JsonArray((JsonNode)id) });

    private static readonly JsonSerializerOptions Opts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write(JsonNode n) => n.ToJsonString(Opts);

    public static JsonNode? Node(object? v) => v switch
    {
        null => null,
        bool b => b,
        long l => l,
        int i => i,
        double d => d,
        string s => s,
        _ => v.ToString(),
    };
}

/// <summary>Human wording for the lists: "Пн, Ср в 09:00 → включить «Утро»".</summary>
internal static class Describe
{
    private static readonly string[] DayNames = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];

    public static string Days(bool[] d)
    {
        if (d.All(x => x)) return "Каждый день";
        if (d.Take(5).All(x => x) && !d[5] && !d[6]) return "По будням";
        if (!d.Take(5).Any(x => x) && d[5] && d[6]) return "По выходным";
        var picked = Enumerable.Range(0, 7).Where(i => d[i]).Select(i => DayNames[i]).ToList();
        return picked.Count == 0 ? "Никогда" : string.Join(", ", picked);
    }

    public static string OpText(string op) => op switch
    {
        "==" => "=",
        "!=" => "≠",
        ">=" => "≥",
        "<=" => "≤",
        _ => op,
    };

    public static string Rule(RuleDef r, HLinkClient c, IReadOnlyList<SceneDef> scenes)
    {
        if (!r.Editable) return "Правило, созданное вручную (только просмотр)";
        string when = r.Trigger switch
        {
            TriggerKind.Time => $"{Days(r.Days)} в {RuleDef.Hhmm(r.AtMinutes)}",
            TriggerKind.Changed => $"Когда меняется «{PropLabel(c, r.When.Dev, r.When.Prop)}»",
            _ => $"Когда «{PropLabel(c, r.When.Dev, r.When.Prop)}» {OpText(r.When.Op)} {ValueText(c, r.When.Dev, r.When.Prop, r.When.Val)}",
        };
        var extra = new List<string>();
        if (r.TimeWindow is { } tw) extra.Add($"с {RuleDef.Hhmm(tw.From)} до {RuleDef.Hhmm(tw.To)}");
        if (r.IfProp != null)
            extra.Add($"если «{PropLabel(c, r.IfProp.Dev, r.IfProp.Prop)}» {OpText(r.IfProp.Op)} {ValueText(c, r.IfProp.Dev, r.IfProp.Prop, r.IfProp.Val)}");
        string acts = string.Join("; ", r.Actions.Select(a => Action(a, c, scenes)));
        return extra.Count > 0 ? $"{when} ({string.Join(", ", extra)}) → {acts}" : $"{when} → {acts}";
    }

    public static string Action(RuleAction a, HLinkClient c, IReadOnlyList<SceneDef> scenes)
    {
        var def = scenes.FirstOrDefault(s => s.Id == a.SceneId);
        string scene = def?.Name is { Length: > 0 } n ? $"«{n}»" : $"«{a.SceneId}» (удалён)";
        if (def?.OneShot == true)
            return a.Kind == ActionKind.SceneOff ? $"ничего ({scene} — разовый)" : "применить " + scene;
        return a.Kind switch
        {
            ActionKind.SceneOn => "включить " + scene,
            ActionKind.SceneOff => "выключить " + scene,
            ActionKind.SceneToggle => "переключить " + scene,
            _ => $"«{PropLabel(c, a.Target.Dev, a.Target.Prop)}» = {ValueText(c, a.Target.Dev, a.Target.Prop, a.Target.Val)}",
        };
    }

    public static (HDevice? Dev, HNodeInfo? Node, HPropInfo? Prop) Find(HLinkClient c, string dev, string path)
    {
        var d = c.Find(dev);
        if (d?.Schema == null) return (d, null, null);
        foreach (var n in d.Schema.Nodes)
            foreach (var p in n.Props)
                if (p.Path == path) return (d, n, p);
        return (d, null, null);
    }

    public static string PropLabel(HLinkClient c, string dev, string path)
    {
        var (d, n, p) = Find(c, dev, path);
        if (p == null) return $"{d?.DisplayName ?? dev} · {path}";
        string prop = p.Role == "power" || n!.Props.Count == 1 ? "" : " · " + p.Label;
        // "Карниз · Карниз · Яркость" -> "Карниз · Яркость"
        string node = string.Equals(n!.Name, d!.DisplayName, StringComparison.CurrentCultureIgnoreCase) ? "" : " · " + n.Name;
        string text = d.DisplayName + node + prop;
        return text;
    }

    public static string ValueText(HLinkClient c, string dev, string path, object? v)
    {
        var (_, _, p) = Find(c, dev, path);
        if (p != null) return p.Format(v);
        return v switch
        {
            bool b => b ? "вкл" : "выкл",
            double d => d.ToString("0.###", CultureInfo.CurrentCulture),
            null => "—",
            _ => v.ToString() ?? "",
        };
    }
}
