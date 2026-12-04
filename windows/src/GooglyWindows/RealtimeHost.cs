using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using GooglyProtocol;
using GooglyRealtime;

namespace GooglyWindows;

/// <summary>
/// The PC's half of live voice. The phone runs the Gemini Live session (its mic, its
/// speaker); the PC hands it a short-lived token, runs its tools (pointing now in M3.3;
/// vision/control in M4), and shows captions beside Bluey's cursor on the overlay.
/// </summary>
public sealed class RealtimeHost
{
    /// <summary>Tools that act on the computer (the rest only look and point).</summary>
    private static readonly HashSet<string> ActionNames =
        new(StringComparer.Ordinal) { "click", "type_text", "press_keys", "scroll", "drag", "open_app", "open_url" };

    private readonly HostSettings _settings;
    private readonly ApiKeyStore _keys;
    private readonly RealtimeMinter _minter;
    private readonly WebResearchClient _research;
    private readonly OverlayWindow _overlay;
    private readonly ReportWindow _reports;
    private readonly Dispatcher _ui;
    private readonly PointingChoreographer _choreographer = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>Populated by M4's <c>look_at_screen</c> so <c>point_at</c> resolves target ids.</summary>
    public ScreenSnapshot? Snapshot { get; set; }

    /// <summary>Tools run one at a time, in the order he asked for them.</summary>
    private Task _toolChain = Task.CompletedTask;

    /// <summary>Optional diagnostics sink (App wires it to %APPDATA%\Googly\log.txt).</summary>
    public Action<string>? Log { get; set; }

    private DispatcherTimer? _captionClear;
    private DispatcherTimer? _readingDone;
    private DispatcherTimer? _choreographyTimer;
    private double _lastReadSeconds = 6.0;
    private bool _dismissedCurrentTurn;
    private string? _lastShownCaption;
    private string? _dismissedCaption;

    /// <summary>True while he's awake and talking with you (false = follow mode).</summary>
    public bool Awake { get; private set; }

    /// <summary>True while a reply is up on screen (keeps pointing held while speaking).</summary>
    public bool Speaking => _choreographer.Speaking;

    public event Action? Changed;

    public RealtimeHost(
        HostSettings settings,
        ApiKeyStore keys,
        RealtimeMinter minter,
        OverlayWindow overlay,
        ReportWindow? reports = null,
        WebResearchClient? research = null)
    {
        _settings = settings;
        _keys = keys;
        _minter = minter;
        _overlay = overlay;
        _reports = reports ?? new ReportWindow();
        _research = research ?? new WebResearchClient();
        _research.Log = message => Log?.Invoke(message);
        _ui = Dispatcher.CurrentDispatcher;

        _overlay.CaptionDismissed += () =>
        {
            _dismissedCurrentTurn = true;
            _dismissedCaption = _lastShownCaption;
            _readingDone?.Stop();
            _readingDone = null;
            SetSpeaking(false);
        };
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>Handles a request from the phone. <paramref name="reply"/> sends a packet back to that phone.</summary>
    public void Handle(Packet packet, Action<Packet> reply)
    {
        switch (packet.Command)
        {
            case "realtimeToken":
                MintFor(packet, reply);
                break;

            case "transcribe":
                // M5 (meeting notes): a recorded chunk. Failure-shaped reply until then.
                reply(new Packet { Command = "transcribe", CallID = packet.CallID, Text = null });
                break;

            case "notes":
                // M5 (meeting notes): the phone's copy of a session.
                reply(new Packet { Command = "notes", CallID = packet.CallID, Text = null });
                break;

            case "awake":
                SetAwake(true);
                break;

            case "asleep":
                SetAwake(false);
                break;

            case "caption":
                var text = (packet.Text ?? "").Trim();
                _readingDone?.Stop();
                _readingDone = null;
                if (text.Length == 0)
                {
                    // A fresh hold-to-ask cleared the bubble: lift any previous dismiss suppression.
                    _dismissedCurrentTurn = false;
                    _dismissedCaption = null;
                    _lastShownCaption = null;
                    ShowCaption(null, forSeconds: 0);
                    SetSpeaking(false);
                }
                else if (!_dismissedCurrentTurn)
                {
                    _dismissedCaption = null;
                    _lastShownCaption = text;
                    ShowCaption(text, forSeconds: 0);
                    SetSpeaking(true);
                }
                break;

            case "captionDone":
                var done = (packet.Text ?? "").Trim();
                if (_dismissedCurrentTurn ||
                    (_dismissedCaption is not null && string.Equals(done, _dismissedCaption, StringComparison.Ordinal)))
                {
                    // Stay closed if the user already dismissed this reply mid-stream or before a duplicate captionDone.
                    _dismissedCurrentTurn = false;
                    SetSpeaking(false);
                    break;
                }
                if (done.Length > 0)
                {
                    _lastShownCaption = done;
                    ShowCaption(done, forSeconds: 0);
                }
                _lastReadSeconds = CaptionGeometry.ReadTimeSeconds(done);
                RearmReadingTimer();
                break;

            case "tool":
                var previous = _toolChain;
                _toolChain = Task.Run(async () =>
                {
                    await previous.ConfigureAwait(false);
                    var result = await RunTool(packet.Tool ?? "", packet.Text ?? "{}").ConfigureAwait(false);
                    reply(new Packet { Command = "toolResult", CallID = packet.CallID, Text = result.Text, Image = result.Image });
                });
                break;
        }
    }

    private async void MintFor(Packet packet, Action<Packet> reply)
    {
        var started = Stopwatch.StartNew();
        try
        {
            Log?.Invoke($"minting live token (model {_settings.RealtimeModel}, control {_settings.ComputerControl})");
            var (token, model) = await _minter.MintAsync(
                _keys.Get("gemini"), _settings.Personality, _settings.ComputerControl,
                _settings.RealtimeModel).ConfigureAwait(true);
            Log?.Invoke($"mint ok for model {model} in {started.ElapsedMilliseconds} ms");
            reply(new Packet { Command = "realtimeToken", CallID = packet.CallID, Text = token, Model = model });
        }
        catch (RealtimeMintException e)
        {
            Log?.Invoke($"mint failed after {started.ElapsedMilliseconds} ms: {e.Message}");
            reply(new Packet { Command = "realtimeToken", CallID = packet.CallID, Text = null, Error = e.Message });
            ShowCaption(e.Message, forSeconds: 6);
        }
        catch (Exception e)
        {
            var message = "Gemini wouldn't start a voice session: something went wrong on the PC — " +
                $"see the log ({e.GetType().Name}: {Truncate(e.Message, 120)}).";
            Log?.Invoke($"mint threw {e.GetType().Name} after {started.ElapsedMilliseconds} ms: {e}");
            reply(new Packet { Command = "realtimeToken", CallID = packet.CallID, Text = null, Error = message });
            ShowCaption(message, forSeconds: 6);
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");

    public void SetAwake(bool on)
    {
        Awake = on;
        _choreographer.SetAwake(on, Now);
        _overlay.Engine.Awake = on;
        _overlay.Engine.BrainMood = null;
        _overlay.Engine.GazeOverride = null;
        if (!on)
        {
            _dismissedCurrentTurn = false;
            _dismissedCaption = null;
            _lastShownCaption = null;
            _readingDone?.Stop();
            _readingDone = null;
            StopChoreography();
            _overlay.SpeechTarget = null;
            _overlay.GoHome();
            ShowCaption(null, forSeconds: 0);
        }
        Changed?.Invoke();
    }

    // MARK: Pointing choreography (FIFO queue + hold times)

    private void SetSpeaking(bool on) => _choreographer.SetSpeaking(on, Now);

    private int EnqueuePoint(Pt spot, RectBox thing)
    {
        _choreographer.Enqueue(spot, thing);
        StartChoreography();
        return _choreographer.PendingCount;
    }

    /// <summary>Stops any active or queued pointing choreography and returns him home.</summary>
    public void StopPointingNow()
    {
        _choreographer.Clear();
        StopChoreography();
        _overlay.Engine.GazeOverride = null;
        _overlay.SpeechTarget = null;
        _overlay.GoHome();
    }

    private void RequestHome()
    {
        _choreographer.RequestHome();
        StartChoreography();
    }

    private void StartChoreography()
    {
        if (_choreographyTimer is null)
        {
            _choreographyTimer = new DispatcherTimer(DispatcherPriority.Render, _ui)
            {
                Interval = TimeSpan.FromMilliseconds(33),
            };
            _choreographyTimer.Tick += (_, _) => Choreograph();
            _choreographyTimer.Start();
        }
        Choreograph();
    }

    private void Choreograph()
    {
        var step = _choreographer.Step(Now, _overlay.Engine.IsHome);
        switch (step.Kind)
        {
            case ChoreographKind.FlyTo:
                _overlay.SpeechTarget = step.Thing;
                _overlay.Engine.GazeOverride = null;
                _overlay.FlyTo(step.Spot);
                break;

            case ChoreographKind.GoHome:
                _overlay.GoHome();
                _overlay.Engine.GazeOverride = null;
                _overlay.SpeechTarget = null;
                StopChoreography();
                break;

            case ChoreographKind.Stop:
                StopChoreography();
                break;
        }
    }

    private void StopChoreography()
    {
        _choreographyTimer?.Stop();
        _choreographyTimer = null;
    }

    // MARK: Captions

    private void RearmReadingTimer()
    {
        _readingDone?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_lastReadSeconds) };
        timer.Tick += (_, _) =>
        {
            _readingDone = null;
            timer.Stop();
            SetSpeaking(false);
            ShowCaption(null, forSeconds: 0);
        };
        _readingDone = timer;
        timer.Start();
    }

    private void ShowCaption(string? text, double forSeconds)
    {
        _captionClear?.Stop();
        _captionClear = null;
        _overlay.Caption = text;
        if (text is not null && forSeconds > 0)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(forSeconds) };
            timer.Tick += (_, _) =>
            {
                _captionClear = null;
                timer.Stop();
                _overlay.Caption = null;
            };
            _captionClear = timer;
            timer.Start();
        }
    }

    // MARK: Tools

    private async Task<(string Text, string? Image)> RunTool(string name, string arguments)
    {
        var args = ParseArgs(arguments);

        if (ActionNames.Contains(name))
        {
            if (!_settings.ComputerControl)
                return ("The user has turned off computer control in the tray menu. You can still look and point.", null);
            return ($"That action ({name}) isn't wired up in this build yet — computer control arrives in the next milestone. Tell the user in a few words.", null);
        }

        switch (name)
        {
            case "look_at_screen":
                return ("I can't see the screen yet — screen viewing arrives in the next milestone. Tell the user in a few words.", null);

            case "point_at":
            {
                var id = TryGetString(args, "target_id").Trim();
                return await _ui.InvokeAsync(() =>
                {
                    if (Snapshot is { } snap)
                    {
                        var found = snap.Find(id);
                        if (found is { } t)
                        {
                            var queued = EnqueuePoint(new Pt(t.Rect.MidX, t.Rect.MaxY + 3), t.Rect);
                            return (queued > 0
                                ? $"Queued: your cursor will point at \"{t.Text}\" after the earlier spots."
                                : $"Pointing at \"{t.Text}\".", (string?)null);
                        }
                        if (!GridMath.TryParseSpotTarget(id, out _, out _))
                            return ($"No target {id}. Use an id from the last look_at_screen.", (string?)null);
                    }

                    // M3 fallback (plan.md §4): accept grid spots before M4's UI reader lands.
                    if (GridMath.TryParseSpotTarget(id, out var gx, out var gy) ||
                        (TryGetDouble(args, "x", out gx) && TryGetDouble(args, "y", out gy)))
                    {
                        var spot = GridMath.GridPoint(gx, gy, _overlay.ScreenBounds);
                        var queued = EnqueuePoint(spot, GridMath.SpotRect(spot));
                        return (queued > 0
                            ? "Queued: your cursor will point there after the earlier spots."
                            : "Pointing there.", (string?)null);
                    }
                    return ("Call look_at_screen first.", (string?)null);
                });
            }

            case "point_at_spot":
            {
                if (!TryGetDouble(args, "x", out var x) || !TryGetDouble(args, "y", out var y))
                    return ("Give x and y.", null);
                return await _ui.InvokeAsync(() =>
                {
                    var spot = GridMath.GridPoint(x, y, _overlay.ScreenBounds);
                    var queued = EnqueuePoint(spot, GridMath.SpotRect(spot));
                    return (queued > 0
                        ? "Queued: your cursor will point there after the earlier spots."
                        : "Pointing there.", (string?)null);
                });
            }

            case "stop_pointing":
                await _ui.InvokeAsync(RequestHome);
                return ("Your cursor will head home once you finish talking.", null);

            case "web_research":
                return await RunWebResearchAsync(TryGetString(args, "question"));

            case "go_to_sleep":
                return ("Going to sleep. Say a very short goodbye.", null);

            default:
                return ($"Unknown tool {name}.", null);
        }
    }

    private async Task<(string Text, string? Image)> RunWebResearchAsync(string rawQuestion)
    {
        var question = rawQuestion.Trim();
        if (string.IsNullOrEmpty(question))
            return ("What should I research?", null);

        await _ui.InvokeAsync(() => _reports.ShowLoading(question));
        var configuredModel = WebResearchClient.ResolveModel(_settings.ResearchModel);
        Log?.Invoke($"web_research start (configured model {configuredModel})");
        try
        {
            var screenContext = Snapshot?.ContextSummary(40);
            var report = await _research.ResearchAsync(
                    _keys.Get("gemini"), question, screenContext, configuredModel)
                .ConfigureAwait(false);
            Log?.Invoke($"web_research ok ({report.Paragraphs.Count} paragraphs, {report.Sources.Count} sources, model {report.Model}, grounding {report.Grounding})");
            await _ui.InvokeAsync(() => _reports.Show(report));
            return (ReportLayout.FormatToolResult(report), null);
        }
        catch (Exception ex)
        {
            Log?.Invoke($"web_research failed (model {configuredModel}): {ex.Message}");
            await _ui.InvokeAsync(() => _reports.ShowError(ex.Message));
            return ($"Research failed: {ex.Message}. Tell the user in a few words.", null);
        }
    }

    private static JsonObject? ParseArgs(string raw)
    {
        try
        {
            return JsonNode.Parse(raw) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetDouble(JsonObject? obj, string key, out double value)
    {
        value = 0;
        var node = obj?[key];
        if (node is null) return false;
        try
        {
            if (node.GetValue<JsonElement>() is { } el)
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetDouble(out value))
                    return double.IsFinite(value);
                if (el.ValueKind == System.Text.Json.JsonValueKind.String &&
                    double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                    return double.IsFinite(value);
            }
        }
        catch { /* fall through */ }
        return false;
    }

    private static string TryGetString(JsonObject? obj, string key)
    {
        var node = obj?[key];
        if (node is null) return "";
        try
        {
            if (node.GetValue<JsonElement>() is { ValueKind: System.Text.Json.JsonValueKind.String } el)
                return el.GetString() ?? "";
        }
        catch { /* fall through */ }
        return "";
    }
}
