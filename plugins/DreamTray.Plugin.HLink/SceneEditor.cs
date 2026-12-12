using System.Windows;
using System.Windows.Controls;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// Create or edit a scene ("снапшот"): its name, what switching it off does, and
/// the list of property values. A property is added with its current value, so
/// "set the room up by hand, then add the lamps" is the quickest way to build one.
/// </summary>
internal static class SceneEditor
{
    private sealed class Row
    {
        public string Dev = "", Prop = "";
        public ValueEditor Editor = null!;
    }

    public static SceneDef? Show(FrameworkElement owner, HLinkClient client, SceneDef? existing, IEnumerable<string> takenIds)
    {
        var w = Dialogs.Make(owner, existing == null ? "Новый снапшот" : $"Снапшот «{existing.Name}»", 640, 600);
        SceneDef? result = null;

        var name = PluginUi.TextBox(existing?.Name ?? "", 260);
        var offMode = PluginUi.IndexCombo(["Вернуть как было", "Выключить свет", "Ничего (разовое применение)"], (int)(existing?.Off ?? SceneOff.Restore), _ => { });
        var offNote = PluginUi.Caption("«Вернуть как было» восстанавливает значения, которые были до включения снапшота. «Выключить свет» выключает всё, что снапшот включал. " +
                                       "«Ничего» — разовый снапшот: он только применяет значения (кнопка «Применить»), включённым не считается и выключать его не нужно.");
        offNote.Margin = new Thickness(0, 4, 0, 0);

        var rows = new List<Row>();
        var rowsPanel = new StackPanel();
        var error = PluginUi.Caption("");
        error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");

        void Rebuild()
        {
            rowsPanel.Children.Clear();
            if (rows.Count == 0)
                rowsPanel.Children.Add(PluginUi.Caption("Пока пусто. Выберите устройство и свойство ниже и нажмите «Добавить»."));
            foreach (var r in rows.ToList())
            {
                var label = PluginUi.Body(Describe.PropLabel(client, r.Dev, r.Prop));
                label.TextWrapping = TextWrapping.Wrap;
                var remove = Dialogs.Small("✕", () => { rows.Remove(r); Rebuild(); });
                remove.Margin = new Thickness(8, 0, 0, 0);
                var right = new StackPanel { Orientation = Orientation.Horizontal };
                right.Children.Add(r.Editor.Element);
                right.Children.Add(remove);
                rowsPanel.Children.Add(PluginUi.Row(label, right, 6));
            }
        }

        Row MakeRow(string dev, string prop, object? val)
        {
            var (_, _, p) = Describe.Find(client, dev, prop);
            return new Row { Dev = dev, Prop = prop, Editor = ValueEditor.For(p, val) };
        }

        foreach (var it in existing?.Items ?? [])
            rows.Add(MakeRow(it.Dev, it.Prop, it.Val));
        Rebuild();

        var picker = new PropPicker(client, PropPicker.Writable);
        var add = PluginUi.Button("Добавить", () =>
        {
            if (picker.Device is not { } d || picker.Prop is not { } p) return;
            rows.RemoveAll(r => r.Dev == d.Id && r.Prop == p.Path);   // one value per property
            rows.Add(MakeRow(d.Id, p.Path, d.Get(p.Path)));
            Rebuild();
        });
        add.Margin = new Thickness(8, 0, 0, 0);
        var addRow = new WrapPanel();
        addRow.Children.Add(picker.Element);
        addRow.Children.Add(add);

        var capture = PluginUi.Button("Записать текущие значения", () =>
        {
            for (int i = 0; i < rows.Count; i++)
                if (client.Find(rows[i].Dev)?.Get(rows[i].Prop) is { } v)
                    rows[i] = MakeRow(rows[i].Dev, rows[i].Prop, v);
            Rebuild();
        });
        capture.HorizontalAlignment = HorizontalAlignment.Left;
        capture.Margin = new Thickness(0, 10, 0, 0);
        var captureNote = PluginUi.Caption("Настройте свет как нужно вручную и нажмите — значения в списке станут текущими.");
        captureNote.Margin = new Thickness(0, 4, 0, 0);

        var body = new StackPanel();
        body.Children.Add(PluginUi.LabelRow("Название", name, 0));
        body.Children.Add(PluginUi.LabelRow("При выключении", offMode, 10));
        body.Children.Add(offNote);
        body.Children.Add(Dialogs.Section("Что включает снапшот"));
        body.Children.Add(rowsPanel);
        body.Children.Add(Dialogs.Section("Добавить свойство", 14));
        body.Children.Add(addRow);
        body.Children.Add(capture);
        body.Children.Add(captureNote);

        var save = PluginUi.Button("Сохранить", () =>
        {
            if (name.Text.Trim().Length == 0) { error.Text = "Введите название."; return; }
            if (rows.Count == 0) { error.Text = "Добавьте хотя бы одно свойство."; return; }
            var s = new SceneDef
            {
                Id = existing?.Id ?? SceneDef.NewId(takenIds, 's'),
                Name = name.Text.Trim(),
                Off = (SceneOff)Math.Max(0, offMode.SelectedIndex),
                Active = existing?.Active ?? false,
            };
            foreach (var r in rows) s.Items.Add(new SceneItem { Dev = r.Dev, Prop = r.Prop, Val = r.Editor.Value });
            result = s;
            w.Close();
        });
        if (PluginUi.Style("AccentButton") is { } accent) save.Style = accent;
        var cancel = PluginUi.Button("Отмена", w.Close);
        var bar = Dialogs.ButtonBar(save, cancel);
        var footer = new StackPanel();
        footer.Children.Add(error);
        footer.Children.Add(bar);

        w.Content = Dialogs.Layout(body, footer);
        w.ShowDialog();
        return result;
    }
}
