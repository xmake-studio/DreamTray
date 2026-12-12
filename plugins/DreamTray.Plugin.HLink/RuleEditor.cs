using System.Windows;
using System.Windows.Controls;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// Automation editor: "Когда" (time of day on chosen weekdays, a property
/// crossing a value, or a property changing), optional "Только если" (a time
/// window, a property condition) and "Сделать" (switch scenes, set properties).
/// Produces the canonical rule JSON; the user only sees the form.
/// </summary>
internal static class RuleEditor
{
    private static readonly string[] OpCodes = ["==", "!=", ">", "<", ">=", "<="];
    private static readonly string[] OpNames = ["=", "≠", ">", "<", "≥", "≤"];
    private static readonly string[] DayNames = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];

    // ---------------------------------------------------------------- small widgets

    private sealed class TimeBox
    {
        public readonly StackPanel Element = new() { Orientation = Orientation.Horizontal };
        private readonly ComboBox _h, _m;
        public TimeBox(int minutes)
        {
            _h = PluginUi.IndexCombo(Enumerable.Range(0, 24).Select(i => i.ToString("00")), minutes / 60, _ => { });
            _m = PluginUi.IndexCombo(Enumerable.Range(0, 60).Select(i => i.ToString("00")), minutes % 60, _ => { });
            _h.MinWidth = _m.MinWidth = 64;
            Element.Children.Add(_h);
            Element.Children.Add(new TextBlock { Text = " : ", VerticalAlignment = VerticalAlignment.Center, Style = PluginUi.Style("BodyText") });
            Element.Children.Add(_m);
        }
        public int Minutes => Math.Max(0, _h.SelectedIndex) * 60 + Math.Max(0, _m.SelectedIndex);
    }

    /// <summary>Property + operator + value (or property only, for "changes").</summary>
    private sealed class Condition
    {
        public readonly StackPanel Element = new();
        private readonly PropPicker _picker;
        private readonly ComboBox? _op;
        private readonly ContentControl _valueHost = new();
        private ValueEditor? _value;

        public Condition(HLinkClient client, PropRef? init, bool withValue)
        {
            _picker = new PropPicker(client, PropPicker.Readable, init?.Dev, init?.Prop);
            Element.Children.Add(_picker.Element);
            if (!withValue) return;
            _op = PluginUi.IndexCombo(OpNames, Math.Max(0, Array.IndexOf(OpCodes, init?.Op ?? "==")), _ => { });
            _op.MinWidth = 64;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            row.Children.Add(_op);
            _valueHost.Margin = new Thickness(8, 0, 0, 0);
            row.Children.Add(_valueHost);
            Element.Children.Add(row);
            void Rebuild(object? v)
            {
                _value = ValueEditor.For(_picker.Prop, v ?? (_picker.Device is { } d && _picker.Prop is { } p ? d.Get(p.Path) : null));
                _valueHost.Content = _value.Element;
            }
            Rebuild(init?.Val);
            _picker.Changed += () => Rebuild(null);
        }

        public PropRef? Read(out string? error)
        {
            error = null;
            if (_picker.Device is not { } d || _picker.Prop is not { } p) { error = "Выберите устройство и свойство."; return null; }
            return new PropRef
            {
                Dev = d.Id,
                Prop = p.Path,
                Op = _op == null ? "changed" : OpCodes[Math.Max(0, _op.SelectedIndex)],
                Val = _value?.Value,
            };
        }
    }

    private sealed class ActionRow
    {
        public readonly Border Element;
        private readonly HLinkClient _client;
        private readonly IReadOnlyList<SceneDef> _scenes;
        private readonly ComboBox _kind;
        private readonly ContentControl _detail = new();
        private ComboBox? _scene;
        private PropPicker? _picker;
        private ValueEditor? _value;

        public ActionRow(HLinkClient client, IReadOnlyList<SceneDef> scenes, RuleAction init, Action<ActionRow> remove)
        {
            _client = client;
            _scenes = scenes;
            _kind = PluginUi.IndexCombo(["Включить снапшот", "Выключить снапшот", "Переключить снапшот", "Установить свойство"], (int)init.Kind, _ => Build(null));
            var x = Dialogs.Small("✕", () => remove(this));
            x.Margin = new Thickness(8, 0, 0, 0);
            var top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            top.Children.Add(_kind);
            top.Children.Add(x);
            _detail.Margin = new Thickness(0, 8, 0, 0);
            var stack = new StackPanel();
            stack.Children.Add(top);
            stack.Children.Add(_detail);
            Element = PluginUi.Card(stack);
            Element.Margin = new Thickness(0, 8, 0, 0);
            Build(init);
        }

        private void Build(RuleAction? init)
        {
            if (_kind.SelectedIndex == (int)ActionKind.SetProp)
            {
                _scene = null;
                _picker = new PropPicker(_client, PropPicker.Writable, init?.Target.Dev, init?.Target.Prop);
                var valueHost = new ContentControl { Margin = new Thickness(0, 8, 0, 0) };
                void Rebuild(object? v)
                {
                    _value = ValueEditor.For(_picker.Prop, v ?? (_picker.Device is { } d && _picker.Prop is { } p ? d.Get(p.Path) : null));
                    valueHost.Content = PluginUi.LabelRow("Значение", _value.Element, 0);
                }
                Rebuild(init?.Target.Val);
                _picker.Changed += () => Rebuild(null);
                var s = new StackPanel();
                s.Children.Add(_picker.Element);
                s.Children.Add(valueHost);
                _detail.Content = s;
            }
            else
            {
                _picker = null;
                _value = null;
                int idx = init == null ? 0 : _scenes.ToList().FindIndex(x => x.Id == init.SceneId);
                _scene = PluginUi.IndexCombo(_scenes.Select(x => x.Name), _scenes.Count == 0 ? -1 : Math.Max(0, idx), _ => { });
                _scene.MinWidth = 220;
                _scene.HorizontalAlignment = HorizontalAlignment.Left;
                _detail.Content = _scenes.Count == 0 ? PluginUi.Caption("Снапшотов пока нет — создайте их на странице плагина.") : _scene;
            }
        }

        public RuleAction? Read(out string? error)
        {
            error = null;
            var kind = (ActionKind)Math.Max(0, _kind.SelectedIndex);
            if (kind == ActionKind.SetProp)
            {
                if (_picker?.Device is not { } d || _picker.Prop is not { } p) { error = "В действии не выбрано свойство."; return null; }
                return new RuleAction { Kind = kind, Target = new PropRef { Dev = d.Id, Prop = p.Path, Val = _value?.Value } };
            }
            if (_scene == null || _scene.SelectedIndex < 0) { error = "В действии не выбран снапшот."; return null; }
            return new RuleAction { Kind = kind, SceneId = _scenes[_scene.SelectedIndex].Id };
        }
    }

    // ---------------------------------------------------------------- window

    public static RuleDef? Show(FrameworkElement owner, HLinkClient client, RuleDef? existing,
                                IReadOnlyList<SceneDef> scenes, IEnumerable<string> takenIds)
    {
        var w = Dialogs.Make(owner, existing == null ? "Новая автоматизация" : $"Автоматизация «{existing.Name}»", 660, 720);
        RuleDef? result = null;
        var r0 = existing ?? new RuleDef();

        var name = PluginUi.TextBox(r0.Name, 260);
        var enabled = PluginUi.Switch(r0.Enabled, _ => { });

        // ---- when
        var whenKind = PluginUi.IndexCombo(["В заданное время", "Когда значение свойства…", "Когда свойство меняется"], (int)r0.Trigger, _ => { });
        whenKind.MinWidth = 240;
        whenKind.HorizontalAlignment = HorizontalAlignment.Left;
        var whenHost = new ContentControl { Margin = new Thickness(0, 10, 0, 0) };

        var at = new TimeBox(r0.AtMinutes);
        var dayBoxes = DayNames.Select((n, i) => new CheckBox
        {
            Content = n,
            IsChecked = r0.Days[i],
            Style = PluginUi.Style("FluentCheckBox"),
            Margin = new Thickness(0, 0, 10, 0),
        }).ToArray();
        var days = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var b in dayBoxes) days.Children.Add(b);
        void SetDays(Func<int, bool> f) { for (int i = 0; i < 7; i++) dayBoxes[i].IsChecked = f(i); }
        var presets = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (label, f) in new (string, Func<int, bool>)[] { ("Каждый день", _ => true), ("Будни", i => i < 5), ("Выходные", i => i >= 5) })
        {
            var b = Dialogs.Small(label, () => SetDays(f));
            b.Margin = new Thickness(0, 0, 8, 0);
            presets.Children.Add(b);
        }
        var timePanel = new StackPanel();
        timePanel.Children.Add(PluginUi.LabelRow("Время", at.Element, 0));
        timePanel.Children.Add(days);
        timePanel.Children.Add(presets);

        var valueCond = new Condition(client, r0.Trigger == TriggerKind.Value ? r0.When : null, withValue: true);
        var changedCond = new Condition(client, r0.Trigger == TriggerKind.Changed ? r0.When : null, withValue: false);
        var changedNote = PluginUi.Caption("Срабатывает на каждое изменение — подходит для кнопок и датчиков движения.");
        changedNote.Margin = new Thickness(0, 6, 0, 0);
        var changedPanel = new StackPanel();
        changedPanel.Children.Add(changedCond.Element);
        changedPanel.Children.Add(changedNote);
        var valueNote = PluginUi.Caption("Срабатывает в момент, когда условие становится выполненным (например, CO₂ поднялся выше 1000).");
        valueNote.Margin = new Thickness(0, 6, 0, 0);
        var valuePanel = new StackPanel();
        valuePanel.Children.Add(valueCond.Element);
        valuePanel.Children.Add(valueNote);

        void ShowWhen() => whenHost.Content = whenKind.SelectedIndex switch { 1 => valuePanel, 2 => changedPanel, _ => timePanel };
        whenKind.SelectionChanged += (_, _) => ShowWhen();
        ShowWhen();

        // ---- only if
        var useWindow = new CheckBox { Content = "Только в интервале времени", IsChecked = r0.TimeWindow != null, Style = PluginUi.Style("FluentCheckBox") };
        var from = new TimeBox(r0.TimeWindow?.From ?? 8 * 60);
        var to = new TimeBox(r0.TimeWindow?.To ?? 23 * 60);
        var windowRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 6, 0, 0) };
        windowRow.Children.Add(new TextBlock { Text = "с ", VerticalAlignment = VerticalAlignment.Center, Style = PluginUi.Style("BodyText") });
        windowRow.Children.Add(from.Element);
        windowRow.Children.Add(new TextBlock { Text = "  до ", VerticalAlignment = VerticalAlignment.Center, Style = PluginUi.Style("BodyText") });
        windowRow.Children.Add(to.Element);
        void SyncWindow() => windowRow.IsEnabled = useWindow.IsChecked == true;
        useWindow.Checked += (_, _) => SyncWindow();
        useWindow.Unchecked += (_, _) => SyncWindow();
        SyncWindow();

        var useIf = new CheckBox { Content = "Только если свойство", IsChecked = r0.IfProp != null, Style = PluginUi.Style("FluentCheckBox"), Margin = new Thickness(0, 12, 0, 0) };
        var ifCond = new Condition(client, r0.IfProp, withValue: true);
        ifCond.Element.Margin = new Thickness(24, 6, 0, 0);
        void SyncIf() => ifCond.Element.IsEnabled = useIf.IsChecked == true;
        useIf.Checked += (_, _) => SyncIf();
        useIf.Unchecked += (_, _) => SyncIf();
        SyncIf();

        // ---- do
        var actions = new List<ActionRow>();
        var actionsPanel = new StackPanel();
        void AddAction(RuleAction a)
        {
            ActionRow? row = null;
            row = new ActionRow(client, scenes, a, r =>
            {
                actions.Remove(r);
                actionsPanel.Children.Remove(r.Element);
            });
            actions.Add(row);
            actionsPanel.Children.Add(row.Element);
        }
        foreach (var a in r0.Actions) AddAction(a);
        if (actions.Count == 0) AddAction(new RuleAction { Kind = scenes.Count > 0 ? ActionKind.SceneOn : ActionKind.SetProp, SceneId = scenes.FirstOrDefault()?.Id ?? "" });
        var addAction = Dialogs.Small("+ Действие", () => AddAction(new RuleAction { Kind = ActionKind.SceneOn, SceneId = scenes.FirstOrDefault()?.Id ?? "" }));
        addAction.HorizontalAlignment = HorizontalAlignment.Left;
        addAction.Margin = new Thickness(0, 8, 0, 0);

        var cooldown = PluginUi.TextBox(r0.CooldownSeconds > 0 ? (r0.CooldownSeconds / 60).ToString() : "", 70);

        // ---- layout
        var body = new StackPanel();
        body.Children.Add(PluginUi.LabelRow("Название", name, 0));
        body.Children.Add(PluginUi.LabelRow("Включена", enabled, 10));
        body.Children.Add(Dialogs.Section("Когда"));
        body.Children.Add(whenKind);
        body.Children.Add(whenHost);
        body.Children.Add(Dialogs.Section("Только если (необязательно)"));
        body.Children.Add(useWindow);
        body.Children.Add(windowRow);
        body.Children.Add(useIf);
        body.Children.Add(ifCond.Element);
        body.Children.Add(Dialogs.Section("Сделать"));
        body.Children.Add(actionsPanel);
        body.Children.Add(addAction);
        body.Children.Add(PluginUi.LabelRow("Не чаще чем раз в, мин", cooldown, 16));

        var error = PluginUi.Caption("");
        error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        var save = PluginUi.Button("Сохранить", () =>
        {
            var r = new RuleDef
            {
                Id = existing?.Id ?? SceneDef.NewId(takenIds, 'a'),
                Name = name.Text.Trim(),
                Enabled = enabled.IsChecked == true,
                Trigger = (TriggerKind)Math.Max(0, whenKind.SelectedIndex),
            };
            if (r.Name.Length == 0) { error.Text = "Введите название."; return; }
            string? err = null;
            switch (r.Trigger)
            {
                case TriggerKind.Time:
                    r.AtMinutes = at.Minutes;
                    for (int i = 0; i < 7; i++) r.Days[i] = dayBoxes[i].IsChecked == true;
                    if (!r.Days.Any(d => d)) err = "Отметьте хотя бы один день недели.";
                    break;
                case TriggerKind.Value:
                    r.When = valueCond.Read(out err) ?? new PropRef();
                    break;
                default:
                    r.When = changedCond.Read(out err) ?? new PropRef();
                    break;
            }
            if (err == null && useWindow.IsChecked == true) r.TimeWindow = (from.Minutes, to.Minutes);
            if (err == null && useIf.IsChecked == true) r.IfProp = ifCond.Read(out err);
            if (err == null)
                foreach (var a in actions)
                {
                    var ra = a.Read(out err);
                    if (ra == null) break;
                    r.Actions.Add(ra);
                }
            if (err == null && r.Actions.Count == 0) err = "Добавьте хотя бы одно действие.";
            if (err == null && cooldown.Text.Trim().Length > 0)
            {
                if (int.TryParse(cooldown.Text.Trim(), out int min) && min >= 0) r.CooldownSeconds = min * 60;
                else err = "Интервал «не чаще» — целое число минут.";
            }
            if (err != null) { error.Text = err; return; }
            result = r;
            w.Close();
        });
        if (PluginUi.Style("AccentButton") is { } accent) save.Style = accent;
        var footer = new StackPanel();
        footer.Children.Add(error);
        footer.Children.Add(Dialogs.ButtonBar(save, PluginUi.Button("Отмена", w.Close)));

        w.Content = Dialogs.Layout(body, footer);
        w.ShowDialog();
        return result;
    }
}
