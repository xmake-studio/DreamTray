using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DreamTray.App.Widgets.BuiltIn;

internal sealed class BlackoutWidgetFactory : IWidgetFactory
{
    public const string Id = "core.blackout";
    public string TypeId => Id;
    public string DisplayName => "Blackout";
    public string Description =>
        "Keep the PC running with every monitor powered down, the serial displays off and the keyboard lighting dark; any mouse-button press brings everything back.";
    public string Glyph => "\uE7E8"; // Power
    public IWidget Create(IWidgetContext context) => new BlackoutWidget(context);
}

/// <summary>
/// One button: the machine keeps running, every monitor powers down, and every
/// serial display (CyberLCD, CyberVFD) has its power cut. The first mouse-button
/// press ends it — Windows wakes the monitors on the press itself, and the mode
/// puts each serial display back the way it was before it started.
///
/// None of the state lives here: the panel is rebuilt when the display
/// configuration changes, which throws widget instances away mid-mode, and the
/// button has to come back showing the truth — the mode still running, the press
/// still armed. The service owns the mode; this widget only draws it.
/// </summary>
internal sealed class BlackoutWidget(IWidgetContext context) : WidgetBase(context)
{
    private IBlackoutMode Blackout => Host.Blackout;

    private StackPanel? _root;
    private Button? _button;
    private TextBlock? _status;
    private DispatcherTimer? _settleTimer;

    /// <summary>
    /// How long the button stays out of reach after the mode ends. The press that
    /// ended the mode ends it inside the mouse hook, before the press is delivered
    /// to this window, and a WPF button fires its click on release — however long
    /// the press is held. While this window runs, the exit press cannot land here
    /// as the click that re-enters the mode.
    /// </summary>
    private const int ExitSettleMs = 600;

    public override string Title => "Blackout";

    protected override FrameworkElement BuildView()
    {
        _root = new StackPanel();

        _button = Ui.Button("Enter blackout", () => Blackout.Enter());
        _status = Ui.Caption("");
        _status.Margin = new Thickness(0, 8, 0, 0);

        _settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ExitSettleMs) };
        _settleTimer.Tick += OnSettleTick;

        _root.Children.Add(_button);
        _root.Children.Add(_status);

        Blackout.ActiveChanged += OnActiveChanged;
        Draw();
        return _root;
    }

    private void OnActiveChanged(bool active)
    {
        if (!active)
        {
            // The press that ended the mode may still be held. Keep the button out
            // of reach until it has certainly been released, then let it be pressed.
            _settleTimer?.Stop();
            _settleTimer?.Start();
        }
        Draw();
    }

    private void OnSettleTick(object? sender, EventArgs e)
    {
        _settleTimer?.Stop();
        Draw();
    }

    private void Draw()
    {
        if (_button == null || _status == null) return;

        bool active = Blackout.IsActive;
        bool settling = _settleTimer != null && _settleTimer.IsEnabled;
        _button.IsEnabled = !active && !settling;
        _button.Content = active ? "Blackout active" : "Enter blackout";
        _status.Text = active
            ? "Press any mouse button to end it — the monitors, the serial displays and the keyboard lighting come straight back."
            : "The PC keeps running; every monitor powers down, the serial displays lose power and the keyboard lighting goes dark. Any mouse-button press brings everything back.";
    }

    public override void Dispose()
    {
        _settleTimer?.Stop();
        _settleTimer = null;
        Blackout.ActiveChanged -= OnActiveChanged;
        base.Dispose();
    }
}