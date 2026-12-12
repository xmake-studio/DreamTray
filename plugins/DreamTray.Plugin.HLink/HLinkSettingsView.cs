using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DreamTray.Plugins.HLink;

/// <summary>
/// Plugin page in DreamTray's Settings: the device list with rename/room, the rule
/// editor, the device's own web page, plus network options (access key, manual
/// addresses). Configuration lives on the devices themselves, so what is set here
/// is what the E-INK panel and every other client sees too.
/// </summary>
internal sealed class HLinkSettingsView : UserControl
{
    private readonly HLinkPlugin _plugin;
    private readonly StackPanel _list = new();
    private readonly TextBlock _status = PluginUi.Caption("");

    public HLinkSettingsView(HLinkPlugin plugin)
    {
        _plugin = plugin;

        var key = PluginUi.TextBox(plugin.AccessKey, 160);
        key.LostKeyboardFocus += (_, _) => plugin.AccessKey = key.Text.Trim();
        var hosts = PluginUi.TextBox(plugin.ManualHosts, 160);
        hosts.LostKeyboardFocus += (_, _) => plugin.ManualHosts = hosts.Text.Trim();

        var search = PluginUi.Button("Найти устройства", async () =>
        {
            _status.Text = "Поиск…";
            using var interest = plugin.Client.AcquireInterest();   // also pulls fresh state
            plugin.Client.Discover();
            await Task.Delay(1500);
            Fill();
        });
        search.HorizontalAlignment = HorizontalAlignment.Left;

        var keyNote = PluginUi.Caption("Нужен, только если на устройствах задан ключ (config → key).");
        keyNote.Margin = new Thickness(0, 4, 0, 0);
        var hostsNote = PluginUi.Caption("IP через запятую — для устройств в другой подсети, куда не доходит широковещание.");
        hostsNote.Margin = new Thickness(0, 4, 0, 0);

        var devicesHeader = Dialogs.Section("Устройства", 18);
        var networkHeader = Dialogs.Section("Сеть", 18);
        Content = PluginUi.Stack(
            new AutomationsPanel(plugin.Client),
            devicesHeader,
            _status,
            search,
            _list,
            networkHeader,
            PluginUi.LabelRow("Ключ доступа", key),
            keyNote,
            PluginUi.LabelRow("Адреса вручную", hosts),
            hostsNote);

        Fill();
        plugin.Client.DeviceChanged += OnChanged;
        Unloaded += (_, _) => plugin.Client.DeviceChanged -= OnChanged;
    }

    private void OnChanged(HDevice _) => Fill();

    private void Fill()
    {
        _list.Children.Clear();
        if (!_plugin.Client.Running)
        {
            _status.Text = "Плагин выключен.";
            return;
        }
        var devices = _plugin.Client.Devices;
        _status.Text = devices.Count == 0
            ? "Устройства не найдены. ПК и устройства должны быть в одной локальной сети."
            : $"Устройств: {devices.Count}, в сети: {devices.Count(d => d.Online)}";
        foreach (var d in devices) _list.Children.Add(DeviceCard(d));
    }

    private FrameworkElement DeviceCard(HDevice d)
    {
        var title = new TextBlock { Text = d.DisplayName, Style = PluginUi.Style("BodyText"), FontWeight = FontWeights.SemiBold };
        var state = PluginUi.Caption(d.Online ? "в сети" : "нет связи");
        state.SetResourceReference(TextBlock.ForegroundProperty, d.Online ? "SuccessBrush" : "DangerBrush");
        string room = string.IsNullOrEmpty(d.Room) ? "" : $"{d.Room} · ";
        var meta = PluginUi.Caption($"{room}{d.Id} · {d.Ip} · fw {d.Fw}");
        meta.Margin = new Thickness(0, 2, 0, 0);

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        void Add(string text, Action a)
        {
            var b = PluginUi.Button(text, a);
            b.Margin = new Thickness(0, 0, 8, 4);
            buttons.Children.Add(b);
        }
        Add("Имя и комната…", () => RenameDialog(d));
        Add("Правила…", () => RulesWindow(d));
        Add("Сведения", () => InfoDialog(d));
        Add("Веб-страница", () =>
        {
            try { Process.Start(new ProcessStartInfo(d.HttpBase + "/") { UseShellExecute = true }); }
            catch { /* no browser */ }
        });
        // Radio-only devices (reached through the bridge) keep Wi-Fi off; it is
        // switched on for a while to flash them over the air.
        var ota = PluginUi.Caption("");
        if (d.Via != null) Add("Wi-Fi для прошивки", () => OpenWifi(d, ota));
        buttons.IsEnabled = d.Online && d.Compatible;

        var card = PluginUi.Card(PluginUi.Stack(PluginUi.Row(title, state), meta, buttons, ota));
        card.Margin = new Thickness(0, 8, 0, 0);
        return card;
    }

    /// <summary>
    /// Opens a 10-minute Wi-Fi window on a radio-only device (GET /hlink/wifi through
    /// the bridge) and shows its IP once it is on the router, for espota / ArduinoOTA.
    /// </summary>
    private async void OpenWifi(HDevice d, TextBlock status)
    {
        status.Text = "Включаю Wi-Fi…";
        using (var res = await _plugin.Client.GetJsonAsync(d, "/hlink/wifi?min=10"))
        {
            if (res == null || !res.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                status.Text = "Устройство не включило Wi-Fi (старая прошивка или нет связи).";
                return;
            }
        }
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(3000);
            using var info = await _plugin.Client.GetJsonAsync(d, "/hlink/info");
            if (info == null) continue;
            var r = info.RootElement;
            string ip = r.TryGetProperty("ip", out var v) ? v.GetString() ?? "" : "";
            if (ip.Length > 0 && ip != "0.0.0.0")
            {
                int left = r.TryGetProperty("wifi", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : 0;
                status.Text = $"Wi-Fi включён: {ip}, ещё {Math.Max(1, left / 60)} мин — можно прошивать по OTA.";
                return;
            }
        }
        status.Text = "Wi-Fi включён, но к роутеру устройство не подключилось.";
    }

    // ------------------------------------------------------------------ dialogs

    private Window MakeWindow(string title, double width, double height)
    {
        var w = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ShowInTaskbar = false,
        };
        w.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
        return w;
    }

    private void RenameDialog(HDevice d)
    {
        var w = MakeWindow($"{d.DisplayName} — имя и комната", 420, 230);
        var name = PluginUi.TextBox(d.Name, 220);
        var room = PluginUi.TextBox(d.Room, 220);
        var result = PluginUi.Caption("");
        var save = PluginUi.Button("Сохранить", async () =>
        {
            var body = JsonSerializer.Serialize(new { name = name.Text.Trim(), room = room.Text.Trim() },
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var (ok, err) = await _plugin.Client.PostJsonAsync(d, "/hlink/config", body);
            if (ok) { _plugin.Client.Discover(); w.Close(); }
            else result.Text = "Ошибка: " + err;
        });
        save.HorizontalAlignment = HorizontalAlignment.Left;
        w.Content = new Border
        {
            Padding = new Thickness(18),
            Child = PluginUi.Stack(
                PluginUi.LabelRow("Имя", name, 0),
                PluginUi.LabelRow("Комната", room),
                PluginUi.Caption("Сохраняется на самом устройстве — его видят все клиенты."),
                save,
                result),
        };
        w.ShowDialog();
    }

    private async void InfoDialog(HDevice d)
    {
        using var doc = await _plugin.Client.GetJsonAsync(d, "/hlink/info");
        if (doc == null) { MessageBox.Show("Устройство не ответило.", d.DisplayName); return; }
        var r = doc.RootElement;
        string Get(string k) => r.TryGetProperty(k, out var v) ? v.ToString() : "—";
        TimeSpan up = TimeSpan.FromSeconds(r.TryGetProperty("up", out var u) ? u.GetDouble() : 0);
        string text =
            $"Прошивка: {Get("fw")} (HLink {Get("lib")})\n" +
            $"Чип: {Get("chip")}, IP {Get("ip")}, MAC {Get("mac")}\n" +
            $"Работает: {(int)up.TotalDays} д {up.Hours} ч {up.Minutes} мин, последний сброс: {Get("reset")}\n" +
            $"Свободно памяти: {Get("heap")} байт, Wi-Fi: {Get("rssi")} dBm, {WifiMode(r)}\n" +
            $"Радио: канал {Get("ch")}{(r.TryGetProperty("hang", out var h) ? $", зависание перед сбросом: место {h}" : "")}\n" +
            $"Подписчиков: {Get("subs")}, знает устройств: {Get("peers")}, правил: {Get("rules")}, ФС: {Get("fs")}";
        MessageBox.Show(text, d.DisplayName);
    }

    private static string WifiMode(JsonElement r)
    {
        if (!r.TryGetProperty("wifi", out var w) || w.ValueKind != JsonValueKind.Number) return "Wi-Fi всегда включён";
        int s = w.GetInt32();
        return s < 0 ? "Wi-Fi всегда включён" : s == 0 ? "Wi-Fi выключен (только радио)" : $"Wi-Fi включён ещё {s / 60} мин";
    }

    private const string RulesExample = """
[
  {
    "id": "evening",
    "name": "Вечер",
    "scene": true,
    "do": [
      {"dev": "smarthome", "prop": "lamp1/on", "val": false},
      {"dev": "smarthome", "prop": "rgb/on", "val": true}
    ]
  },
  {
    "id": "wake",
    "name": "Подъём",
    "when": {"at": "07:30", "days": "12345"},
    "do": [{"dev": "cornice", "prop": "light/on", "val": true}]
  }
]
""";

    private void RulesWindow(HDevice d)
    {
        var w = MakeWindow($"{d.DisplayName} — правила и сцены", 640, 560);
        var editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Style = PluginUi.Style("FluentTextBox"),
            Text = "Загрузка…",
        };
        var result = PluginUi.Caption("");

        async Task Load()
        {
            string? text = await _plugin.Client.GetTextAsync(d, "/hlink/rules");
            if (text == null) { editor.Text = "[]"; result.Text = "Не удалось прочитать правила."; return; }
            try
            {
                using var doc = JsonDocument.Parse(text);
                editor.Text = JsonSerializer.Serialize(doc.RootElement,
                    new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
            catch { editor.Text = text; }
        }

        var save = PluginUi.Button("Сохранить на устройство", async () =>
        {
            string json;
            try
            {
                using var doc = JsonDocument.Parse(editor.Text);
                json = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
            catch (JsonException e) { result.Text = "Ошибка JSON: " + e.Message; return; }
            var (ok, err) = await _plugin.Client.PostJsonAsync(d, "/hlink/rules", json);
            result.Text = ok ? "Сохранено. Правила выполняются на устройстве." : "Устройство отклонило: " + err;
        });
        var example = PluginUi.Button("Вставить пример", () => editor.Text = RulesExample.Trim());
        var reload = PluginUi.Button("Перечитать", async () => await Load());
        var runBox = PluginUi.TextBox("", 120);
        var run = PluginUi.Button("Запустить", async () =>
        {
            var r = await _plugin.Client.RunAsync(d, runBox.Text.Trim());
            result.Text = r.Ok ? $"Запущено: {runBox.Text.Trim()}" : $"Не удалось: {r.Error}";
        });

        var bar = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var b in new FrameworkElement[] { save, example, reload, runBox, run })
        {
            b.Margin = new Thickness(0, 0, 8, 4);
            bar.Children.Add(b);
        }

        var help = PluginUi.Caption(
            "Триггер when: {dev, prop, op, val} или {at:\"HH:MM\", days:\"1234567\"}; сцена: \"scene\": true. " +
            "Условия if: [{dev, prop, op, val}, {time:[\"22:00\",\"07:00\"]}]. Действия do: [{dev, prop, val}], val может быть \"toggle\". " +
            "Подробно — HLink/docs/PROTOCOL.md §9.");

        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        help.Margin = new Thickness(0, 0, 0, 8);
        Grid.SetRow(help, 0);
        Grid.SetRow(editor, 1);
        Grid.SetRow(bar, 2);
        Grid.SetRow(result, 3);
        grid.Children.Add(help);
        grid.Children.Add(editor);
        grid.Children.Add(bar);
        grid.Children.Add(result);
        w.Content = grid;
        w.Loaded += async (_, _) => await Load();
        w.ShowDialog();
    }
}
