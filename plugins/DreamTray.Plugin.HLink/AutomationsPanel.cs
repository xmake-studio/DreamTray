using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// "Снапшоты" and "Автоматизации" sections of the plugin page. Both live on the
/// scene host (the device whose schema has a node of kind "scenes"); this panel
/// reads them over HTTP, edits them through forms and writes the whole list back.
/// A scene's on/off switch is the host's ordinary property scenes/&lt;id&gt;.
/// </summary>
internal sealed class AutomationsPanel : StackPanel
{
    private readonly HLinkClient _client;
    private readonly StackPanel _scenesList = new();
    private readonly StackPanel _rulesList = new();
    private readonly TextBlock _status = PluginUi.Caption("");
    private readonly ComboBox _hostCombo;
    private readonly Dictionary<string, ToggleButton> _sceneSwitches = new(StringComparer.Ordinal);
    private List<HDevice> _hosts = [];
    private HDevice? _host;
    private List<SceneDef> _scenes = [];
    private List<RuleDef> _rules = [];
    private bool _busy, _updating;
    private IDisposable? _interest;

    public AutomationsPanel(HLinkClient client)
    {
        _client = client;
        _hostCombo = PluginUi.IndexCombo([], -1, i =>
        {
            if (_updating || i < 0 || i >= _hosts.Count) return;
            _host = _hosts[i];
            _ = Reload();
        });
        var hostRow = PluginUi.LabelRow("Хранятся на устройстве", _hostCombo, 0);

        var addScene = Dialogs.Small("+ Снапшот", () => EditScene(null));
        var addRule = Dialogs.Small("+ Автоматизация", () => EditRule(null));

        Children.Add(Dialogs.Section("Снапшоты и автоматизации", 18));
        Children.Add(PluginUi.Caption(
            "Снапшот запоминает состояние выбранных ламп и других устройств. Его можно включить и выключить " +
            "здесь, на пульте, в виджете или автоматизацией. При выключении всё возвращается как было."));
        Children.Add(hostRow);
        Children.Add(_status);
        Children.Add(Header("Снапшоты", addScene));
        Children.Add(_scenesList);
        Children.Add(Header("Автоматизации", addRule));
        Children.Add(_rulesList);

        _client.DeviceChanged += OnDeviceChanged;
        _client.ValuesChanged += OnValues;
        Loaded += (_, _) => { _interest ??= _client.AcquireInterest(); RefreshHosts(); };
        Unloaded += (_, _) =>
        {
            _interest?.Dispose();
            _interest = null;
            _client.DeviceChanged -= OnDeviceChanged;
            _client.ValuesChanged -= OnValues;
        };
        RefreshHosts();
    }

    private static Grid Header(string text, Button add)
    {
        var t = Dialogs.Section(text, 0);
        t.Margin = new Thickness(0);
        var g = PluginUi.Row(t, add, 14);
        return g;
    }

    private static bool IsHost(HDevice d) => d.Schema?.Nodes.Any(n => n.Kind == "scenes") == true;

    private void RefreshHosts()
    {
        var hosts = _client.Devices.Where(IsHost).ToList();
        bool changed = !hosts.Select(h => h.Id).SequenceEqual(_hosts.Select(h => h.Id));
        _hosts = hosts;
        if (changed)
        {
            _updating = true;
            _hostCombo.Items.Clear();
            foreach (var h in hosts) _hostCombo.Items.Add(h.DisplayName);
            _host = hosts.FirstOrDefault(h => h.Id == _host?.Id) ?? hosts.FirstOrDefault();
            _hostCombo.SelectedIndex = _host == null ? -1 : hosts.IndexOf(_host);
            _updating = false;
            _hostCombo.IsEnabled = hosts.Count > 1;
            _ = Reload();
        }
        else if (_host == null)
        {
            Render();
        }
    }

    private void OnDeviceChanged(HDevice d)
    {
        if (!IsHost(d) && _hosts.All(h => h.Id != d.Id)) return;
        // A schema change on the host means its scene list changed (here or on the panel).
        if (!_busy && d.Id == _host?.Id && d.SchemaRev != _seenRev) { _ = Reload(); return; }
        RefreshHosts();
    }

    private uint _seenRev;

    private void OnValues(HDevice d, IReadOnlyList<string> paths)
    {
        if (d.Id != _host?.Id) return;
        foreach (var p in paths)
        {
            if (!p.StartsWith("scenes/", StringComparison.Ordinal)) continue;
            if (_sceneSwitches.TryGetValue(p["scenes/".Length..], out var sw))
            {
                _updating = true;
                sw.IsChecked = HValue.AsBool(d.Get(p));
                _updating = false;
            }
        }
    }

    // ---------------------------------------------------------------- load / save

    private async Task Reload()
    {
        if (_host == null) { Render(); return; }
        var host = _host;
        _seenRev = host.SchemaRev;
        _status.Text = "Загрузка…";
        using var scenes = await _client.GetJsonAsync(host, "/hlink/scenes");
        string? rulesText = await _client.GetTextAsync(host, "/hlink/rules");
        if (host != _host) return;
        if (scenes == null || rulesText == null)
        {
            _status.Text = $"{host.DisplayName} не ответил.";
            return;
        }
        _scenes = SceneDef.ParseList(scenes.RootElement, host.Id);
        try
        {
            using var rules = JsonDocument.Parse(rulesText);
            _rules = RuleDef.ParseList(rules.RootElement, host.Id);
        }
        catch (JsonException) { _rules = []; }
        _status.Text = "";
        Render();
    }

    /// <summary>
    /// Sends one change (put or del by id) and re-reads both lists, so what is
    /// shown always includes entries saved meanwhile from the panel.
    /// </summary>
    private async Task<bool> Save(string path, string body)
    {
        if (_host == null) return false;
        _busy = true;
        _status.Text = "Сохранение…";
        var (ok, err) = await _client.PostJsonAsync(_host, path, body);
        _busy = false;
        if (!ok)
        {
            _status.Text = "Не сохранилось: " + err;
            return false;
        }
        await Reload();
        return true;
    }

    // ---------------------------------------------------------------- lists

    private void Render()
    {
        _scenesList.Children.Clear();
        _rulesList.Children.Clear();
        _sceneSwitches.Clear();
        if (_host == null)
        {
            _status.Text = "В сети нет устройства, хранящего снапшоты (обычно это «Свет» — SmartHome).";
            return;
        }
        if (_scenes.Count == 0) _scenesList.Children.Add(Empty("Снапшотов пока нет."));
        foreach (var s in _scenes) _scenesList.Children.Add(SceneCard(s));
        if (_rules.Count == 0) _rulesList.Children.Add(Empty("Автоматизаций пока нет."));
        foreach (var r in _rules) _rulesList.Children.Add(RuleCard(r));
    }

    private static TextBlock Empty(string text)
    {
        var t = PluginUi.Caption(text);
        t.Margin = new Thickness(0, 6, 0, 0);
        return t;
    }

    private FrameworkElement SceneCard(SceneDef s)
    {
        var title = new TextBlock { Text = s.Name, Style = PluginUi.Style("BodyText"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        FrameworkElement control;
        if (s.OneShot)
        {
            control = Dialogs.Small("Применить", async () =>
            {
                if (_host == null) return;
                var r = await _client.SetAsync(_host, "scenes/" + s.Id, true);
                _status.Text = r.Ok ? $"«{s.Name}» применён." : $"«{s.Name}»: нет ответа от {_host.DisplayName}.";
            });
        }
        else
        {
            bool active = _host?.Get("scenes/" + s.Id) is bool b ? b : s.Active;
            var sw = PluginUi.Switch(active, async on =>
            {
                if (_updating || _host == null) return;
                var r = await _client.SetAsync(_host, "scenes/" + s.Id, on);
                if (!r.Ok) _status.Text = $"«{s.Name}»: нет ответа от {_host.DisplayName}.";
            });
            _sceneSwitches[s.Id] = sw;
            control = sw;
        }
        var what = string.Join(", ", s.Items.Take(4).Select(i => Describe.PropLabel(_client, i.Dev, i.Prop)));
        if (s.Items.Count > 4) what += $" и ещё {s.Items.Count - 4}";
        string mode = s.Off switch { SceneOff.Lights => "Выключение: выключить свет.", SceneOff.None => "Разовый.", _ => "Выключение: вернуть как было." };
        var meta = PluginUi.Caption($"{what}. {mode}");
        meta.Margin = new Thickness(0, 2, 0, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(Dialogs.Small("Изменить", () => EditScene(s)));
        var del = Dialogs.Small("Удалить", () => DeleteScene(s));
        del.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(del);
        var card = PluginUi.Card(PluginUi.Stack(PluginUi.Row(title, control), meta, buttons));
        card.Margin = new Thickness(0, 8, 0, 0);
        return card;
    }

    private FrameworkElement RuleCard(RuleDef r)
    {
        var title = new TextBlock { Text = r.Name.Length > 0 ? r.Name : r.Id, Style = PluginUi.Style("BodyText"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var sw = PluginUi.Switch(r.Enabled, async on =>
        {
            if (_updating) return;
            r.Enabled = on;
            if (!await Save("/hlink/rules", Json.Put(r.ToNode()))) { r.Enabled = !on; Render(); }
        });
        var meta = PluginUi.Caption(Describe.Rule(r, _client, _scenes));
        meta.Margin = new Thickness(0, 2, 0, 0);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(r.Editable
            ? Dialogs.Small("Изменить", () => EditRule(r))
            : Dialogs.Small("Показать", () => MessageBox.Show(r.ToNode().ToJsonString(new JsonSerializerOptions { WriteIndented = true }), r.Name)));
        var del = Dialogs.Small("Удалить", () => DeleteRule(r));
        del.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(del);
        var card = PluginUi.Card(PluginUi.Stack(PluginUi.Row(title, sw), meta, buttons));
        card.Margin = new Thickness(0, 8, 0, 0);
        return card;
    }

    // ---------------------------------------------------------------- actions

    private async void EditScene(SceneDef? s)
    {
        if (_host == null) return;
        var edited = SceneEditor.Show(this, _client, s, _scenes.Select(x => x.Id));
        if (edited == null) return;
        await Save("/hlink/scenes", Json.Put(edited.ToNode()));
    }

    private async void DeleteScene(SceneDef s)
    {
        var users = _rules.Where(r => r.Actions.Any(a => a.SceneId == s.Id && a.Kind != ActionKind.SetProp)).Select(r => $"«{r.Name}»").ToList();
        string text = $"Удалить снапшот «{s.Name}»?";
        if (users.Count > 0) text += $"\n\nОн используется в автоматизациях: {string.Join(", ", users)}. Эти действия перестанут работать.";
        if (MessageBox.Show(text, "Снапшот", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await Save("/hlink/scenes", Json.Del(s.Id));
    }

    private async void EditRule(RuleDef? r)
    {
        if (_host == null) return;
        var edited = RuleEditor.Show(this, _client, r, _scenes, _rules.Select(x => x.Id));
        if (edited == null) return;
        await Save("/hlink/rules", Json.Put(edited.ToNode()));
    }

    private async void DeleteRule(RuleDef r)
    {
        if (MessageBox.Show($"Удалить автоматизацию «{r.Name}»?", "Автоматизация", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await Save("/hlink/rules", Json.Del(r.Id));
    }
}
