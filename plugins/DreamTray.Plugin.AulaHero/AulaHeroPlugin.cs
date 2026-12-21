using System.Windows;

namespace DreamTray.Plugins.AulaHero;

/// <summary>
/// Puts an AULA HERO magnetic keyboard (HERO 84 HE and its siblings) into
/// DreamTray's blackout mode: entering the blackout turns the keyboard's backlight
/// and light bar off, and leaving it turns them back on exactly as they were —
/// effect, colour, brightness and speed.
///
/// The keyboard keeps its lighting in its own memory, so "off" is written to the
/// keyboard rather than streamed: the lighting record of each zone is read, kept,
/// and written back with its mode zeroed. Coming back writes the kept record. A
/// zone that was already dark is left alone and not touched on the way back.
///
/// The kept records are mirrored into the plugin's settings. If DreamTray dies
/// mid-blackout, the next start finds them and puts the lighting back — without
/// that, the keyboard would stay dark until someone found AULA's app.
///
/// All USB I/O runs on a pool thread, one job at a time: a keyboard that is slow to
/// answer must not stall the blackout button or the UI thread that runs it.
/// </summary>
public sealed class AulaHeroPlugin : DreamPluginBase, IDevicePower
{
    private readonly object _gate = new();
    private Task _queue = Task.CompletedTask;

    /// <summary>Records to put back, by zone. Guarded by <see cref="_gate"/>.</summary>
    private readonly Dictionary<LightZone, byte[]> _saved = [];

    private volatile bool _started;
    /// <summary>The lighting has been cut and not yet asked back.</summary>
    private volatile bool _dark;

    private string _status = "Stopped.";
    private string _model = "";

    public override string Id => "aulahero";
    public override string Name => "AULA HERO keyboard";
    public override string Description =>
        "Turns the keyboard's backlight and light bar off during blackout, and back on after.";
    public override string Version => "1.0";

    // ---- persisted settings ----

    /// <summary>Whether the blackout turns the per-key backlight off.</summary>
    public bool DarkenKeys
    {
        get => Host.Storage.Get("blackoutKeys", true);
        set => Host.Storage.Set("blackoutKeys", value);
    }

    /// <summary>Whether the blackout turns the light bar off.</summary>
    public bool DarkenBar
    {
        get => Host.Storage.Get("blackoutBar", true);
        set => Host.Storage.Set("blackoutBar", value);
    }

    private static string SavedKey(LightZone zone) => $"saved{zone}";

    /// <summary>Connection state, for the settings page.</summary>
    public string Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>Raised (UI thread) when <see cref="Status"/> changes.</summary>
    public event Action? StatusChanged;

    // ---------------------------------------------------------------- lifecycle

    public override void Start()
    {
        if (_started) return;
        _started = true;

        // Records left behind by a run that ended mid-blackout. Loaded here, on the
        // UI thread that owns the settings, and put back by the first job below.
        lock (_gate)
        {
            foreach (var zone in Enum.GetValues<LightZone>())
            {
                string hex = Host.Storage.Get(SavedKey(zone), "");
                if (hex.Length == 14)
                {
                    try { _saved[zone] = Convert.FromHexString(hex); }
                    catch (FormatException) { }
                }
            }
        }

        Enqueue("connect", keyboard =>
        {
            Describe(keyboard);
            if (!_dark && HasSaved())
            {
                Host.Log("aulahero: putting back lighting left off by an interrupted blackout");
                RestoreLighting(keyboard);
            }
        });
        Host.Log("aulahero: started");
    }

    public override void Stop()
    {
        if (!_started) return;
        // Never leave the keyboard dark behind a plugin that is going away.
        if (_dark) SetDevicePower(true);
        _started = false;

        Task pending;
        lock (_gate) pending = _queue;
        // Jobs never wait on the UI thread (storage writes are posted, not sent),
        // so waiting for them here, on the UI thread, cannot deadlock.
        pending.Wait(3000);

        SetStatus("Stopped.");
        Host.Log("aulahero: stopped");
    }

    public override void Dispose()
    {
        Stop();
        base.Dispose();
    }

    // ---------------------------------------------------------------- blackout

    /// <summary>
    /// True while the plugin is enabled and the lighting has not been cut. A
    /// disabled plugin reports false, so the blackout leaves the keyboard alone.
    /// </summary>
    public bool DevicePowered => _started && !_dark;

    public void SetDevicePower(bool on)
    {
        if (!on)
        {
            if (_dark) return;
            _dark = true;
            // Read on the calling (UI) thread, which owns the settings.
            var zones = new List<LightZone>();
            if (DarkenKeys) zones.Add(LightZone.Keys);
            if (DarkenBar) zones.Add(LightZone.Bar);
            Enqueue("lighting off", keyboard => DarkenLighting(keyboard, zones));
        }
        else
        {
            _dark = false;
            Enqueue("lighting on", RestoreLighting);
        }
    }

    /// <summary>Turn the lighting off for a few seconds, from the settings page.</summary>
    public void Test()
    {
        if (_dark || !_started) return;
        SetDevicePower(false);
        var dispatcher = Application.Current?.Dispatcher;
        Task.Delay(3000).ContinueWith(_ =>
        {
            if (dispatcher != null) dispatcher.BeginInvoke(() => SetDevicePower(true));
            else SetDevicePower(true);
        }, TaskScheduler.Default);
    }

    /// <summary>Probe the keyboard again, from the settings page.</summary>
    public void Recheck() => Enqueue("check", Describe);

    // ---------------------------------------------------------------- jobs

    private void Describe(HeroKeyboard keyboard)
    {
        string model = keyboard.ReadModel();
        int firmware = keyboard.ReadFirmware();
        lock (_gate) _model = model;
        SetStatus($"Connected: {model}, firmware {firmware:X4}.");
    }

    private void DarkenLighting(HeroKeyboard keyboard, List<LightZone> zones)
    {
        int cut = 0;
        foreach (var zone in zones)
        {
            byte[] record = keyboard.ReadLighting(zone);
            if (record[0] == 0) continue; // already dark: nothing to put back later

            // Kept (and persisted) before the write, so a crash between the two
            // still leaves the way back on disk.
            lock (_gate) _saved[zone] = record;
            PersistSaved();

            byte[] off = (byte[])record.Clone();
            off[0] = 0;
            keyboard.WriteLighting(zone, off);
            cut++;
        }
        SetStatus($"{ModelOr("Keyboard")}: lighting off.");
        Host.Log($"aulahero: lighting off ({cut} zone(s))");
    }

    private void RestoreLighting(HeroKeyboard keyboard)
    {
        KeyValuePair<LightZone, byte[]>[] pending;
        lock (_gate) pending = [.. _saved];
        if (pending.Length == 0)
        {
            SetStatus($"{ModelOr("Keyboard")}: lighting on.");
            return;
        }

        int restored = 0;
        foreach (var (zone, record) in pending)
        {
            // Lit again by someone else meanwhile (the keyboard's own Fn keys, AULA's
            // app): theirs is newer than ours, so it stays.
            if (keyboard.ReadLighting(zone)[0] == 0)
            {
                keyboard.WriteLighting(zone, record);
                restored++;
            }
            lock (_gate) _saved.Remove(zone);
        }
        PersistSaved();
        SetStatus($"{ModelOr("Keyboard")}: lighting on.");
        Host.Log($"aulahero: lighting restored ({restored} zone(s))");
    }

    private bool HasSaved()
    {
        lock (_gate) return _saved.Count > 0;
    }

    private string ModelOr(string fallback)
    {
        lock (_gate) return _model.Length > 0 ? _model : fallback;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>
    /// Run a job against the keyboard on a pool thread, after every job queued
    /// before it. The keyboard is opened for the job and closed after it.
    /// </summary>
    private void Enqueue(string what, Action<HeroKeyboard> job)
    {
        lock (_gate)
            _queue = _queue.ContinueWith(_ => Run(what, job), TaskScheduler.Default);
    }

    private void Run(string what, Action<HeroKeyboard> job)
    {
        try
        {
            using var keyboard = HeroKeyboard.Open();
            if (keyboard == null)
            {
                SetStatus("Not found. The keyboard has to be connected by its USB cable.");
                Host.Log($"aulahero: {what}: no HERO keyboard connected");
                return;
            }
            job(keyboard);
        }
        catch (Exception ex)
        {
            SetStatus($"Could not talk to the keyboard ({what}): {ex.Message}");
            Host.Log($"aulahero: {what} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Mirror the kept records into the settings. Posted to the UI thread, which
    /// owns the settings tree, and never waited on: <see cref="Stop"/> waits for
    /// the job queue on that same thread.
    /// </summary>
    private void PersistSaved()
    {
        Dictionary<LightZone, string> snapshot;
        lock (_gate) snapshot = _saved.ToDictionary(p => p.Key, p => Convert.ToHexString(p.Value));

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(() =>
        {
            foreach (var zone in Enum.GetValues<LightZone>())
                Host.Storage.Set(SavedKey(zone), snapshot.GetValueOrDefault(zone, ""));
            Host.Storage.Save();
        });
    }

    private void SetStatus(string status)
    {
        lock (_gate) _status = status;
        Application.Current?.Dispatcher.BeginInvoke(() => StatusChanged?.Invoke());
    }

    // ---------------------------------------------------------------- UI

    public override FrameworkElement? CreateSettingsView() => new AulaHeroSettingsView(this);
}
