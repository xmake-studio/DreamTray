using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace DreamTray.Blackout;

/// <summary>
/// The blackout mode: every monitor powered down and every plugin device's power
/// cut, while the PC keeps running. The first mouse-button press ends it.
///
/// The monitors are powered down with the same broadcast Windows itself uses for
/// "turn off the display" — SC_MONITORPOWER — which is a display power-down, not
/// a dark frame: the panel backlight goes off, and any mouse button or key wakes
/// it again, which is exactly the exit this mode wants. The serial displays are
/// cut through the plugin contract (<see cref="IDevicePower"/>), each one's state
/// remembered on the way in and put back the way it was on the way out — a device
/// that was already off stays off.
///
/// All the state lives here rather than in a widget: the panel is rebuilt when
/// the display configuration changes, which throws widget instances away, and the
/// mode has to survive that and still be shown truthfully by whatever widget
/// comes back.
/// </summary>
public sealed class BlackoutService : IBlackoutMode
{
    /// <summary>
    /// Presses inside this window after entering are ignored. It covers the click
    /// that entered the mode, so a quick double-click cannot end the mode the
    /// instant it started.
    /// </summary>
    private const long EnterGuardMs = 250;

    /// <summary>
    /// <see cref="Enter"/> is refused inside this window after an exit: the press
    /// that ended the mode may still be landing on the button that starts it, and
    /// re-entering from that would be an accident. The press's click fires on
    /// release however long the press is held, so the window covers the whole
    /// press — the widget keeps its button out of reach for the same span.
    /// </summary>
    private const long ExitGraceMs = 600;

    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _log;
    private readonly Func<IEnumerable<IDevicePower>> _devices;

    /// <summary>How each device was powered when the mode started, so the way out can put them back.</summary>
    private readonly List<(IDevicePower Device, bool WasPowered)> _restore = [];

    private nint _hook;
    private readonly LowLevelMouseProc _hookProc;
    private long _enterGuardUntil;
    private long _exitGraceUntil;

    public bool IsActive { get; private set; }

    public event Action<bool>? ActiveChanged;

    public BlackoutService(
        Dispatcher dispatcher, Action<string> log, Func<IEnumerable<IDevicePower>> devices)
    {
        _dispatcher = dispatcher;
        _log = log;
        _devices = devices;
        // Rooted: the hook holds a reference to the callback, and a collected
        // delegate would take the message dispatch down with it.
        _hookProc = OnMouseHook;
    }

    // ---------------------------------------------------------------- entering

    public void Enter()
    {
        // The hook only fires on a thread that pumps messages. Every real caller
        // is the UI thread; this keeps that true for a caller that is not.
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Invoke(new Action(Enter));
            return;
        }

        if (IsActive) return;

        long now = Environment.TickCount64;
        if (now < _exitGraceUntil)
        {
            _log("blackout: enter refused — still inside the exit grace window");
            return;
        }

        // The hook goes first: entering without a way out is not acceptable, so a
        // failed install aborts before anything is touched.
        if (!InstallHook())
        {
            _log("blackout: the mouse hook could not be installed — not entering");
            return;
        }

        // Remember how every device was powered, so the way out can put them
        // back. A device that was already off stays off.
        _restore.Clear();
        foreach (var device in _devices())
        {
            try
            {
                bool was = device.DevicePowered;
                _restore.Add((device, was));
                if (was) device.SetDevicePower(false);
            }
            catch (Exception ex) { _log($"blackout: cutting device power failed: {ex.Message}"); }
        }

        IsActive = true;
        _enterGuardUntil = now + EnterGuardMs;
        ActiveChanged?.Invoke(true);
        _log($"blackout started: {_restore.Count(r => r.WasPowered)} device power(s) cut, monitors off");

        SendMonitorPower(MonitorPowerOff);
    }

    // ---------------------------------------------------------------- exiting

    public void Exit()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Invoke(new Action(Exit));
            return;
        }
        ExitCore("requested");
    }

    /// <summary>End the mode. The caller must be on the UI thread.</summary>
    private void ExitCore(string reason)
    {
        if (!IsActive) return;

        IsActive = false;
        _exitGraceUntil = Environment.TickCount64 + ExitGraceMs;
        RemoveHook();

        int restored = 0;
        foreach (var (device, was) in _restore)
        {
            if (!was) continue;
            try { device.SetDevicePower(true); restored++; }
            catch (Exception ex) { _log($"blackout: restoring device power failed: {ex.Message}"); }
        }
        _restore.Clear();

        ActiveChanged?.Invoke(false);
        _log($"blackout ended ({reason}): {restored} device power(s) restored; the monitors wake on the press itself");
    }

    // ---------------------------------------------------------------- monitors

    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint SC_MONITORPOWER = 0xF170;
    private const uint SMTO_BLOCK = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    /// <summary>
    /// The "turn the monitor off" value of SC_MONITORPOWER: every monitor goes to its
    /// powered-down state — backlight off, panel fully dark rather than merely dimmed —
    /// and any mouse button or key wakes them again. Broadcast, so it covers all
    /// monitors at once.
    /// </summary>
    private static readonly nint MonitorPowerOff = unchecked((nint)(2));

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(
        nint hWnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out uint result);

    private void SendMonitorPower(nint lParam)
    {
        try
        {
            SendMessageTimeout(unchecked((nint)0xFFFF), WM_SYSCOMMAND, (nint)SC_MONITORPOWER,
                lParam, SMTO_BLOCK | SMTO_ABORTIFHUNG, 1000, out _);
        }
        catch (Exception ex) { _log($"blackout: the monitor power broadcast failed: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- the mouse hook

    private const int WH_MOUSE_LL = 14;

    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_XBUTTONDOWN = 0x020B;

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("kernel32.dll")]
    private static extern nint GetModuleHandle(string? lpModuleName);

    private bool InstallHook()
    {
        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule;
        if (module == null) return false;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _hookProc, GetModuleHandle(module.ModuleName), 0);
        return _hook != 0;
    }

    private void RemoveHook()
    {
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    /// <summary>
    /// Runs on the UI thread, inside the message dispatch of every mouse event.
    /// A button down ends the mode — one shot: the hook comes out first so nothing
    /// fires behind this press, then the mode ends on the spot. Everything done
    /// here is quick and non-blocking, which a low-level hook callback demands.
    /// </summary>
    private nint OnMouseHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && IsActive && Environment.TickCount64 >= _enterGuardUntil)
        {
            int msg = (int)wParam;
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
            {
                RemoveHook();
                ExitCore("mouse press");
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}