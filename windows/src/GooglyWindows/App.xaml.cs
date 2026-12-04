using System.IO;
using System.Windows;
using GooglyProtocol;
using GooglyRealtime;

namespace GooglyWindows;

/// <summary>
/// The tray application — the port of GooglyMac's AppDelegate. Wires the phone server,
/// the mDNS advertiser, the face driver, the tray icon, the wake/sleep hotkey
/// (Ctrl+Alt+Space, the Mac ⌥Space stand-in per PARITY.md D1) and, from M2 on, the
/// Realtime half: key minting, captions and the tool relay.
/// </summary>
public partial class App : Application
{
    private PhoneServer _server = null!;
    private MdnsAdvertiser _advertiser = null!;
    private TrayIcon _tray = null!;
    private OverlayWindow _overlay = null!;
    private HotKeys _hotKeys = null!;

    private HostSettings _settings = null!;
    private ApiKeyStore _keys = null!;
    private RealtimeMinter _minter = null!;
    private RealtimeHost _host = null!;
    private ReportWindow _reports = null!;
    private GeminiSelfTest _selfTest = null!;

    private string _logPath = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Googly", "log.txt");
        try { Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!); } catch { /* best effort */ }
        Log($"Bluey {GetType().Assembly.GetName().Version} starting");

        DispatcherUnhandledException += (_, ev) =>
        {
            Log("unhandled: " + ev.Exception);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => Log("unhandled: " + ev.ExceptionObject);

        var hostName = HostName;
        Log($"host name: {hostName}");

        _settings = new HostSettings();
        _keys = new ApiKeyStore();
        _minter = new RealtimeMinter();

        _server = new PhoneServer(hostName) { Log = Log };
        _overlay = new OverlayWindow(_server, _settings);
        _reports = new ReportWindow();
        _host = new RealtimeHost(_settings, _keys, _minter, _overlay, _reports);
        _host.Changed += UpdateTray;
        _host.Log += Log;
        _selfTest = new GeminiSelfTest(_settings, _keys, _minter, text => _overlay.Caption = text, Log);
        _server.Started += port => Dispatcher.BeginInvoke(() =>
        {
            try { _advertiser.Dispose(); } catch { /* not started yet */ }
            try
            {
                _advertiser = new MdnsAdvertiser(hostName, port);
                Log($"advertising {GooglyService.Type} as \"{hostName}\" on port {port}" +
                    (port == PhoneServer.DefaultPort ? "" : " (fixed port was taken — fell back to an ephemeral one)") +
                    " (TXT go=pc)");
            }
            catch (Exception ex)
            {
                // v0.3.5: PhoneServer swallows exceptions thrown by Started handlers
                // (listeners must not break the server), so an advertiser that dies —
                // e.g. a multicast API refusing to bind — used to vanish with the app
                // still running, just invisible on mDNS. Say it out loud instead.
                Log($"advertising FAILED ({ex.GetType().Name}: {ex.Message}) — the phone cannot discover this PC via mDNS; a typed PC address on the phone still works");
            }
            Log("if no phone ever connects: allow this app through Windows Firewall (a new folder counts as a new app), and only one Bluey PC app should run");
        });
        _server.PhonesChanged += names => Dispatcher.BeginInvoke(() =>
        {
            Log(names.Count == 0 ? "no phones connected" : $"phones: {string.Join(", ", names)}");
            if (names.Count == 0 && _host.Awake)
            {
                // Auto-sleep when the last phone disconnects while he's awake,
                // exactly like the original.
                Log("last phone disconnected — going to sleep");
                _host.SetAwake(false);
            }
            UpdateTray();
        });
        _server.RequestReceived += (packet, reply) => Dispatcher.BeginInvoke(() =>
            _host.Handle(packet, reply));
        _server.Start();

        _tray = new TrayIcon();
        _tray.WakeToggleRequested += ToggleAwake;
        _tray.ComputerControlToggled += SetComputerControl;
        _tray.StopActionsRequested += StopActions;
        _tray.PointHereRequested += PointHere;
        _tray.FollowMouseToggled += SetFollowMouse;
        _tray.StopPointingRequested += () => _host.StopPointingNow();
        _tray.TalkTestRequested += () => _overlay.TalkTest();
        _tray.MoodSelected += v => _settings.Mood = v;
        _tray.CursorSizeSelected += v => _settings.CursorSize = v;
        _tray.PhonePositionSelected += v => _settings.PhonePosition = v;
        _tray.OpenNotesRequested += OpenMeetingNotes;
        _tray.EditPersonalityRequested += EditPersonality;
        _tray.EditKeysRequested += EditKeys;
        _tray.TrailSelected += v => _settings.Trail = v;
        _tray.GlowToggled += v => _settings.Glow = v;
        _tray.ShowCursorToggled += v => _settings.ShowCursor = v;
        _tray.TestGeminiRequested += _selfTest.RunFromTray;
        _tray.TestMotionRequested += () => PlayMotionTour();
        _tray.QuitRequested += Quit;
        SyncTraySettings();
        UpdateTray();

        _hotKeys = new HotKeys(_tray.Hwnd);
        _tray.HotKeyMessage += _hotKeys.Handle;
        _hotKeys.Pressed += HandleHotKey;

        // The M3 overlay replaces the M1 face driver and M2 caption window: the character
        // on screen drives the phone's face and carries Bluey's speech cloud.
        _settings.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            _overlay.ApplySettings();
            SyncTraySettings();
        });
        _overlay.Show();
        var demoOut = Environment.GetEnvironmentVariable("BLUEY_DEMO_OUT");
        RunDemoIfAsked(e.Args, demoOut);

        // The original asks for an API key on first launch, half a second in (skipped in screenshot demo runs).
        if (string.IsNullOrEmpty(demoOut) && _keys.Get("gemini") is null)
        {
            ScheduleOnce(0.5, () =>
            {
                if (_keys.Get("gemini") is null) EditKeys();
            });
        }
    }

    private readonly List<System.Windows.Threading.DispatcherTimer> _tourTimers = new();

    private void RunDemoIfAsked(string[] args, string? demoOut)
    {
        var researchMode = Environment.GetEnvironmentVariable("BLUEY_DEMO_RESEARCH");
        if (!string.IsNullOrWhiteSpace(researchMode))
        {
            var rMode = researchMode.Trim().ToLowerInvariant();
            var question = Environment.GetEnvironmentVariable("BLUEY_DEMO_TEXT") ?? "Who is the Prime Minister of India?";
            if (rMode == "loading")
            {
                _reports.ShowLoading(question);
            }
            else
            {
                var sample = new ResearchReport(
                    question,
                    "Current Prime Minister of India",
                    [
                        "Narendra Modi is the current Prime Minister of India, having led the Union Government since May 2014 and secured a third consecutive term in June 2024.",
                        "He heads the Council of Ministers and represents the Varanasi constituency in the Lok Sabha.",
                    ],
                    [
                        new ResearchSource("Prime Minister of India — Gov.in", "https://pmindia.gov.in/"),
                        new ResearchSource("Wikipedia: Narendra Modi", "https://en.wikipedia.org/wiki/Narendra_Modi"),
                    ]);
                _reports.Show(sample);
                if (rMode == "expanded") _reports.ToggleExpanded();
            }
            if (!string.IsNullOrWhiteSpace(demoOut))
            {
                var captureAt = double.TryParse(Environment.GetEnvironmentVariable("BLUEY_DEMO_AT"),
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                    ? parsed : 0.4;
                ScheduleOnce(captureAt, () =>
                {
                    try { _reports.SaveSnapshot(demoOut); }
                    finally { Quit(); }
                });
            }
            return;
        }

        var mode = args.Any(a => string.Equals(a, "--demo-tour", StringComparison.OrdinalIgnoreCase))
            ? "tour"
            : Environment.GetEnvironmentVariable("BLUEY_DEMO_BUBBLE");
        if (string.IsNullOrWhiteSpace(mode) && string.IsNullOrWhiteSpace(demoOut)) return;

        var width = SystemParameters.PrimaryScreenWidth;
        var height = SystemParameters.PrimaryScreenHeight;
        var trailEnv = Environment.GetEnvironmentVariable("BLUEY_DEMO_TRAIL");
        if (!string.IsNullOrWhiteSpace(trailEnv)) _overlay.TrailOverride = trailEnv;

        Rect? demoTarget = null;
        if (!string.IsNullOrWhiteSpace(mode))
        {
            var normalized = mode.Trim().ToLowerInvariant();
            if (normalized == "tour")
            {
                PlayMotionTour(trailEnv);
            }
            else
            {
                var y = normalized == "top" ? 40 : height * 0.55;
                var thing = new Rect(width * 0.3, y, 90, 22);
                demoTarget = thing;
                var text = Environment.GetEnvironmentVariable("BLUEY_DEMO_TEXT")
                    ?? "That's the prompt box, where you type to Bluey. Cheeky little thing.";
                ScheduleOnce(0.45, () =>
                {
                    if (normalized != "home")
                    {
                        _overlay.SpeechTarget = new RectBox(thing.Left, thing.Top, thing.Width, thing.Height);
                        _overlay.FlyTo(new Pt(thing.Left + thing.Width / 2, thing.Bottom + 3));
                    }
                    _overlay.Caption = text;
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(demoOut))
        {
            var isSpeechDemo = !string.IsNullOrWhiteSpace(mode) &&
                !string.Equals(mode.Trim(), "tour", StringComparison.OrdinalIgnoreCase);
            var captureAt = double.TryParse(Environment.GetEnvironmentVariable("BLUEY_DEMO_AT"),
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : (isSpeechDemo ? 2.5 : 1.45);
            ScheduleOnce(captureAt, () =>
            {
                try { _overlay.SaveSnapshot(demoOut, demoTarget); }
                finally { Quit(); }
            });
        }
    }

    private void PlayMotionTour(string? trailEnv = null)
    {
        foreach (var t in _tourTimers) t.Stop();
        _tourTimers.Clear();

        Log("previewing M3.2 motion & effects");
        var width = SystemParameters.PrimaryScreenWidth;
        var height = SystemParameters.PrimaryScreenHeight;
        _overlay.ShowCursorOverride = true;

        ScheduleTour(0.15, () =>
        {
            _overlay.TrailOverride = string.IsNullOrWhiteSpace(trailEnv) ? "comet" : trailEnv;
            _overlay.FlyTo(new Pt(width * 0.28, height * 0.35));
        });
        ScheduleTour(1.35, () =>
        {
            _overlay.ClickEffect(_overlay.Engine.Tip, right: false);
            _overlay.Bubble(KeyLabel.Format(Environment.GetEnvironmentVariable("BLUEY_DEMO_TEXT") ?? "ctrl+t"), life: 1.5);
        });
        ScheduleTour(2.05, () => _overlay.TypedEffect("Bluey"));
        ScheduleTour(2.75, () => _overlay.FlyTo(new Pt(width * 0.28, height * 0.72)));
        ScheduleTour(3.2, () =>
        {
            _overlay.TrailOverride = "string";
            _overlay.FlyTo(new Pt(width * 0.72, height * 0.44));
        });
        ScheduleTour(4.45, () =>
        {
            _overlay.ClickEffect(_overlay.Engine.Tip, right: true);
            _overlay.Bubble(KeyLabel.Format("ctrl+shift+p"), life: 1.4);
        });
        ScheduleTour(6.0, () => _overlay.GoHome());
        ScheduleTour(7.6, () =>
        {
            _overlay.TrailOverride = null;
            _overlay.ShowCursorOverride = null;
        });
    }

    private void ScheduleTour(double seconds, Action action) =>
        _tourTimers.Add(ScheduleOnce(seconds, action));

    private static System.Windows.Threading.DispatcherTimer ScheduleOnce(double seconds, Action action)
    {
        var timer = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
        return timer;
    }

    /// <summary>Ctrl+Alt+Space or the menu item — same as double-tapping him on the phone.</summary>
    private void ToggleAwake()
    {
        if (_server.PhoneNames.Count == 0) return; // the menu item is disabled without a phone; the key is a no-op
        Log(_host.Awake ? "broadcast sleep" : "broadcast wake");
        _server.Broadcast(new Packet { Command = _host.Awake ? "sleep" : "wake" });
    }

    /// <summary>Wakes him again so a new personality or set of tools takes effect right away.</summary>
    private void RestartIfAwake()
    {
        if (!_host.Awake) return;
        _server.Broadcast(new Packet { Command = "sleep" });
        ScheduleOnce(1, () => _server.Broadcast(new Packet { Command = "wake" }));
    }

    private void EditKeys()
    {
        var previousLiveModel = _settings.RealtimeModel;
        var window = new KeyWindow(_keys, _settings);
        if (window.ShowDialog() == true &&
            !string.Equals(previousLiveModel, _settings.RealtimeModel, StringComparison.Ordinal))
        {
            RestartIfAwake();
        }
    }

    private void EditPersonality()
    {
        var window = new PersonalityWindow(RealtimeSpec.Personality(_settings.Personality));
        window.ShowDialog();
        if (window.Result is null) return; // cancelled
        _settings.Personality = window.Result;
        RestartIfAwake(); // his instructions change with the personality
    }

    private void UpdateTray()
    {
        _tray.UpdatePhones(_server.PhoneNames, _host.Awake);
        _tray.UpdateConnectionInfo(
            _server.Port == PhoneServer.DefaultPort
                ? $"Listening on port {PhoneServer.DefaultPort} — {LocalAddresses()}"
                : $"Listening on port {_server.Port} (ephemeral)");
        // He's awake and talking with you: no dozing off at the screen.
        if (_overlay is not null) _overlay.Engine.Awake = _host.Awake;
    }

    /// <summary>Dispatches the seven global Ctrl+Alt hotkeys (PARITY.md D1–D2).</summary>
    private void HandleHotKey(HotKeyAction action)
    {
        switch (action)
        {
            case HotKeyAction.WakeSleep:
                ToggleAwake();
                break;
            case HotKeyAction.PointHere:
                PointHere();
                break;
            case HotKeyAction.FollowMouse:
                SetFollowMouse(!_settings.FollowMouse);
                break;
            case HotKeyAction.StopPointing:
                _host.StopPointingNow();
                break;
            case HotKeyAction.TalkTest:
                _overlay.TalkTest();
                break;
            case HotKeyAction.ShowCursor:
                _settings.ShowCursor = !_settings.ShowCursor;
                break;
            case HotKeyAction.StopHim:
                StopActions();
                break;
        }
    }

    private void SetComputerControl(bool enabled)
    {
        _settings.ComputerControl = enabled;
        RestartIfAwake();
    }

    private void SetFollowMouse(bool enabled)
    {
        _settings.FollowMouse = enabled;
        _overlay.GoHome();
    }

    private void PointHere()
    {
        if (!NativeMethods.GetCursorPos(out var pt)) return;
        _overlay.SpeechTarget = null;
        _overlay.FlyTo(_overlay.ScreenToDip(pt.X, pt.Y));
    }

    private void StopActions()
    {
        _host.StopPointingNow();
        _overlay.Bubble("Stopped", life: 1.4);
        Log("stopped by user");
    }

    private void OpenMeetingNotes()
    {
        try
        {
            var dir = TrayCatalog.NotesDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log($"could not open meeting notes: {ex.Message}");
        }
    }

    /// <summary>Keeps the tray's menu checkmarks in step with the settings file.</summary>
    private void SyncTraySettings() =>
        _tray.UpdateSettings(
            _settings.ComputerControl,
            _settings.FollowMouse,
            _settings.Mood,
            _settings.CursorSize,
            _settings.PhonePosition,
            _settings.Trail,
            _settings.Glow,
            _settings.ShowCursor);

    /// <summary>The PC's own LAN IPv4s, so the user can type one on a USB-cable setup.</summary>
    private static string LocalAddresses()
    {
        try
        {
            var ips = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                            n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
            return ips.Count == 0 ? "no network found" : string.Join(" · ", ips);
        }
        catch
        {
            return "no network found";
        }
    }

    private void Quit()
    {
        Log("quitting");
        try { _reports.CloseCard(); _reports.Close(); } catch { /* already closed */ }
        try { _overlay.Close(); } catch { /* already closed */ }
        _hotKeys.Dispose();
        _settings.Dispose();
        _tray.Dispose();
        try { _advertiser.Dispose(); } catch { /* not started */ }
        _server.Dispose();
        Shutdown();
    }

    /// <summary>File log — thread-safe (the phone server logs from socket threads).</summary>
    private readonly object _logGate = new();

    private void Log(string message)
    {
        try
        {
            lock (_logGate)
            {
                File.AppendAllText(_logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\n");
            }
        }
        catch { /* logging must never crash the app */ }
    }

    private static string HostName
    {
        get
        {
            try
            {
                var name = System.Net.Dns.GetHostName();
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch { /* fall through to MachineName */ }
            return Environment.MachineName;
        }
    }
}
