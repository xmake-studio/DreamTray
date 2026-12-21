using System.Windows;
using System.Windows.Controls;

namespace DreamTray.Plugins.AulaHero;

/// <summary>
/// The plugin's page in DreamTray's Settings window: whether the keyboard was
/// found, which lighting zones the blackout turns off, and a short test.
/// </summary>
internal sealed class AulaHeroSettingsView : UserControl
{
    private readonly AulaHeroPlugin _plugin;
    private readonly TextBlock _status = PluginUi.Caption("");

    public AulaHeroSettingsView(AulaHeroPlugin plugin)
    {
        _plugin = plugin;

        var keys = PluginUi.Switch(plugin.DarkenKeys, on => _plugin.DarkenKeys = on);
        var bar = PluginUi.Switch(plugin.DarkenBar, on => _plugin.DarkenBar = on);

        var note = PluginUi.Caption(
            "During blackout the chosen zones go dark; when it ends they come back with the same " +
            "effect, colour and brightness.");
        note.Margin = new Thickness(0, 4, 0, 0);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var test = PluginUi.Button("Test (3 s off)", _plugin.Test);
        var recheck = PluginUi.Button("Check again", _plugin.Recheck);
        recheck.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(test);
        buttons.Children.Add(recheck);

        Content = PluginUi.Stack(
            _status,
            PluginUi.LabelRow("Turn off the key backlight", keys),
            PluginUi.LabelRow("Turn off the light bar", bar),
            note,
            buttons);

        UpdateStatus();
        plugin.StatusChanged += UpdateStatus;
        Unloaded += (_, _) => plugin.StatusChanged -= UpdateStatus;
    }

    private void UpdateStatus() => _status.Text = _plugin.Status;
}
