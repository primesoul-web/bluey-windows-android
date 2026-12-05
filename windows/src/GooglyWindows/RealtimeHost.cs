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
    private DispatcherTimer? _pointingDone;
    private DispatcherTimer? _choreographyTimer;
    private IntPtr _lastTargetHwnd;
    private double _lastReadSeconds = 6.0;
    private bool _dismissedCurrentTurn;
    private string? _lastShownCaption;
    private string? _dismissedCaption;

    private readonly object _actionGate = new();
    private CancellationTokenSource _actionCts = new();
    private double _stoppedUntil;

    private CancellationToken CurrentActionToken
    {
        get { lock (_actionGate) return _actionCts.Token; }
    }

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
            _pointingDone?.Stop();
            _pointingDone = null;
            SetSpeaking(false);
            RequestHome();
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
                _pointingDone?.Stop();
                _pointingDone = null;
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
                var callId = packet.CallID;
                var toolName = packet.Tool ?? "";
                var toolArgs = packet.Text ?? "{}";
                _toolChain = Task.Run(async () =>
                {
                    try { await previous.ConfigureAwait(false); }
                    catch { /* previous tool exception must never wedge the serial chain */ }

                    (string Text, string? Image) result;
                    try
                    {
                        result = await RunTool(toolName, toolArgs).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        result = (ComputerControlLogic.RefusalMessages.EmergencyStopped, null);
                    }
                    catch (Exception ex)
                    {
                        Log?.Invoke($"tool {toolName} threw {ex.GetType().Name}: {ex.Message}");
                        result = ($"Tool {toolName} failed: {ex.Message}", null);
                    }
                    reply(new Packet { Command = "toolResult", CallID = callId, Text = result.Text, Image = result.Image });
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
            _pointingDone?.Stop();
            _pointingDone = null;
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

    /// <summary>Emergency stop (Ctrl+Alt+S / Stop Him): aborts drags/actions cleanly, sets 6 s lockout, returns home.</summary>
    public void StopActions()
    {
        _stoppedUntil = Now + ComputerControlLogic.StopRefusalSeconds;
        CancellationTokenSource oldCts;
        lock (_actionGate)
        {
            oldCts = _actionCts;
            _actionCts = new CancellationTokenSource();
        }
        try { oldCts.Cancel(); } catch { /* already cancelled */ }
        oldCts.Dispose();

        ComputerControl.AbortDragIfNeeded();
        _overlay.SetDragging(false);
        StopPointingNow();
        _overlay.Bubble("Stopped", life: 1.6);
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
            _pointingDone?.Stop();
            _pointingDone = null;
            SetSpeaking(false);
            ShowCaption(null, forSeconds: 0);
            if (_choreographer.PendingCount == 0 && !_overlay.Engine.IsHome)
                RequestHome();
        };
        _readingDone = timer;
        timer.Start();

        // Release pointing focus shortly after speech ends so Bluey doesn't hover over apps for 15+ seconds,
        // while keeping the readable caption bubble docked above his phone icon for the full read timer.
        _pointingDone?.Stop();
        var pointTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Clamp(_lastReadSeconds * 0.25, 0.45, 1.4)),
        };
        pointTimer.Tick += (_, _) =>
        {
            _pointingDone = null;
            pointTimer.Stop();
            SetSpeaking(false);
            if (_choreographer.PendingCount == 0 && !_overlay.Engine.IsHome)
                RequestHome();
        };
        _pointingDone = pointTimer;
        pointTimer.Start();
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
        var ct = CurrentActionToken;

        if (ActionNames.Contains(name))
        {
            if (ComputerControlLogic.CheckActionGate(
                    _settings.ComputerControl,
                    Now,
                    _stoppedUntil,
                    ComputerControl.IsTrustedForForeground()) is { } refusal)
            {
                Log?.Invoke($"tool {name} refused: {refusal}");
                return (refusal, null);
            }
            return await RunActionAsync(name, args, ct).ConfigureAwait(false);
        }

        switch (name)
        {
            case "look_at_screen":
                return await LookAsync(prefix: null, ct).ConfigureAwait(false);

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

    private async Task<(string Text, string? Image)> LookAsync(string? prefix, CancellationToken ct)
    {
        try
        {
            var cap = await ScreenReader.CaptureAsync(_overlay, _reports, ct).ConfigureAwait(false);
            Snapshot = cap.Snapshot;
            if (cap.TargetHwnd != IntPtr.Zero)
                _lastTargetHwnd = cap.TargetHwnd;
            var mouseDip = await _ui.InvokeAsync(() =>
            {
                var px = ComputerControl.GetMousePositionPx();
                return _overlay.ScreenToDip(px.X, px.Y);
            });

            var notice = cap.BlockedByAdmin && _settings.ComputerControl
                ? "(Clickable controls are hidden while an administrator window is foregrounded unless Bluey runs as administrator.)"
                : null;
            var text = cap.Snapshot.FormatLookResult(prefix, mouseDip, notice);
            Log?.Invoke(
                $"look_at_screen ok (app={cap.Snapshot.AppName ?? "-"}, controls={cap.Snapshot.Controls.Count}, " +
                $"lines={cap.Snapshot.Lines.Count}, jpegKB={cap.JpegBase64.Length * 3 / 4 / 1024})");
            return (text, cap.JpegBase64);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"look_at_screen failed: {ex.GetType().Name}: {ex.Message}");
            const string problem = "I couldn't see the screen right now.";
            return (prefix is null ? problem : $"{prefix} {problem}", null);
        }
    }

    private async Task<(string Text, string? Image)> RunActionAsync(string name, JsonObject? args, CancellationToken ct)
    {
        await _ui.InvokeAsync(TakeControl);
        try
        {
            switch (name)
            {
                case "click":
                {
                    var spot = await ResolveSpotAsync(args, "target_id", "x", "y").ConfigureAwait(false);
                    if (spot is not { } target)
                        return ("Tell me what to click: a target id from look_at_screen, or x and y.", null);

                    var right = TryGetBool(args, "right");
                    var count = TryGetBool(args, "double") ? 2 : 1;
                    Log?.Invoke($"action click ({(right ? "right" : count == 2 ? "double" : "left")}) on {target.Name}");
                    await FlyToAsync(target.Point, ct).ConfigureAwait(false);
                    var clickPx = await _ui.InvokeAsync(() =>
                    {
                        _overlay.ClickEffect(target.Point, right);
                        return _overlay.DipToScreenPx(target.Point);
                    });
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    await ComputerControl.ClickAsync(clickPx, right, count, _lastTargetHwnd, ct).ConfigureAwait(false);

                    await Task.Delay(320, ct).ConfigureAwait(false);
                    var verb = right ? "Right-clicked" : count == 2 ? "Double-clicked" : "Clicked";
                    return await LookAsync($"{verb} {(target.Name == "that spot" ? "there" : $"\"{target.Name}\"")}.", ct).ConfigureAwait(false);
                }

                case "type_text":
                {
                    var text = TryGetString(args, "text");
                    if (string.IsNullOrEmpty(text))
                        return ("Nothing to type.", null);

                    await ComputerControl.EnsureKeyboardTargetForegroundAsync(_lastTargetHwnd, ct).ConfigureAwait(false);
                    var (scaleX, scaleY) = await _ui.InvokeAsync(() => ScreenReader.GetPrimaryScale(_overlay));
                    var field = ControlsReader.FocusedField(scaleX, scaleY);
                    if (field.Secure)
                    {
                        Log?.Invoke("action type_text refused: password field");
                        return (ComputerControlLogic.RefusalMessages.PasswordField, null);
                    }

                    var screenBounds = await _ui.InvokeAsync(() => _overlay.ScreenBounds);
                    if (field.FrameDip is { } f &&
                        f.Right > 0 && f.Bottom > 0 && f.Left < screenBounds.Width && f.Top < screenBounds.Height &&
                        f.Height < screenBounds.Height * 0.6)
                    {
                        await FlyToAsync(new Pt(f.Left + Math.Min(28, f.Width * 0.2), f.Bottom + 2), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await _ui.InvokeAsync(() =>
                        {
                            if (_overlay.Engine.IsHome) _overlay.Dock();
                        });
                    }

                    Log?.Invoke($"action type_text ({text.Length} chars, return={TryGetBool(args, "press_return")})");
                    await ComputerControl.TypeAsync(
                        text,
                        chunk => _ui.BeginInvoke(() => _overlay.TypedEffect(chunk)),
                        ct).ConfigureAwait(false);

                    if (TryGetBool(args, "press_return"))
                    {
                        await Task.Delay(100, ct).ConfigureAwait(false);
                        await ComputerControl.EnsureKeyboardTargetForegroundAsync(_lastTargetHwnd, ct).ConfigureAwait(false);
                        ComputerControl.PressKeyCombo(new ComputerControlLogic.ParsedKeyCombo(Array.Empty<ushort>(), 0x0D, false, "↩"));
                        await _ui.InvokeAsync(() => _overlay.Bubble("↩"));
                        await Task.Delay(480, ct).ConfigureAwait(false);
                        return await LookAsync("Typed it and pressed Return.", ct).ConfigureAwait(false);
                    }
                    return ("Typed it.", null);
                }

                case "press_keys":
                {
                    var keys = TryGetString(args, "keys").Trim();
                    if (ComputerControlLogic.IsRefusedShortcut(keys))
                    {
                        Log?.Invoke($"action press_keys refused: {keys}");
                        return (ComputerControlLogic.RefusalMessages.DangerousShortcut, null);
                    }

                    if (!ComputerControlLogic.TryParseKeyCombo(keys, out var parsed, out var error))
                        return (error, null);

                    Log?.Invoke($"action press_keys {keys} -> {parsed.DisplayLabel}");
                    await _ui.InvokeAsync(() =>
                    {
                        if (_overlay.Engine.IsHome) _overlay.Dock();
                    });
                    await ComputerControl.EnsureKeyboardTargetForegroundAsync(_lastTargetHwnd, ct).ConfigureAwait(false);
                    ComputerControl.PressKeyCombo(parsed);
                    await _ui.InvokeAsync(() => _overlay.Bubble(parsed.DisplayLabel));
                    await Task.Delay(380, ct).ConfigureAwait(false);
                    return await LookAsync($"Pressed {keys}.", ct).ConfigureAwait(false);
                }

                case "scroll":
                {
                    var amount = TryGetDouble(args, "amount", out var scrollAmt) ? (double?)scrollAmt : null;
                    var spec = ComputerControlLogic.ComputeScroll(TryGetString(args, "direction"), amount);
                    var resolved = await ResolveSpotAsync(args, "target_id", "x", "y").ConfigureAwait(false);
                    var point = resolved?.Point ?? await _ui.InvokeAsync(() =>
                    {
                        var b = _overlay.ScreenBounds;
                        return new Pt(b.Width / 2, b.Height / 2);
                    });

                    Log?.Invoke($"action scroll {spec.DirectionName} (dy={spec.Dy}, dx={spec.Dx})");
                    await FlyToAsync(point, ct).ConfigureAwait(false);
                    var pxPt = await _ui.InvokeAsync(() =>
                    {
                        _overlay.Bubble(spec.Arrow);
                        return _overlay.DipToScreenPx(point);
                    });
                    await ComputerControl.ScrollAsync(spec, pxPt, _lastTargetHwnd, ct).ConfigureAwait(false);

                    await Task.Delay(250, ct).ConfigureAwait(false);
                    return await LookAsync($"Scrolled {spec.DirectionName}.", ct).ConfigureAwait(false);
                }

                case "drag":
                {
                    var fromOpt = await ResolveSpotAsync(args, "from_id", "from_x", "from_y").ConfigureAwait(false);
                    var toOpt = await ResolveSpotAsync(args, "to_id", "to_x", "to_y").ConfigureAwait(false);
                    if (fromOpt is not { } from || toOpt is not { } to)
                        return ("Tell me where to drag from and to (ids or x and y).", null);

                    Log?.Invoke($"action drag {from.Name} -> {to.Name}");
                    await FlyToAsync(from.Point, ct).ConfigureAwait(false);
                    var (fromPx, toPx) = await _ui.InvokeAsync(() =>
                    {
                        _overlay.Engine.Press(0.1, _overlay.CurrentClockNow);
                        _overlay.SetDragging(true);
                        _overlay.FlyTo(to.Point);
                        return (_overlay.DipToScreenPx(from.Point), _overlay.DipToScreenPx(to.Point));
                    });
                    try
                    {
                        await ComputerControl.PerformDragAsync(fromPx, toPx, _lastTargetHwnd, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await _ui.InvokeAsync(() => _overlay.SetDragging(false));
                    }

                    await Task.Delay(280, ct).ConfigureAwait(false);
                    return await LookAsync("Dragged it.", ct).ConfigureAwait(false);
                }

                case "open_app":
                {
                    var appName = TryGetString(args, "name").Trim();
                    if (string.IsNullOrEmpty(appName))
                        return ("Which app?", null);

                    Log?.Invoke($"action open_app {appName}");
                    await _ui.InvokeAsync(() =>
                    {
                        if (_overlay.Engine.IsHome) _overlay.Dock();
                        _overlay.Bubble($"Opening {appName}");
                    });
                    var (result, appHwnd) = await ComputerControl.OpenAppAsync(appName, ct).ConfigureAwait(false);
                    if (appHwnd != IntPtr.Zero)
                        _lastTargetHwnd = appHwnd;
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    return await LookAsync(result, ct).ConfigureAwait(false);
                }

                case "open_url":
                {
                    var rawUrl = TryGetString(args, "url").Trim();
                    Log?.Invoke($"action open_url {rawUrl}");
                    await _ui.InvokeAsync(() =>
                    {
                        if (_overlay.Engine.IsHome) _overlay.Dock();
                    });
                    var (ok, result, host, browserHwnd) = await ComputerControl.OpenUrlAsync(rawUrl, ct).ConfigureAwait(false);
                    if (browserHwnd != IntPtr.Zero)
                        _lastTargetHwnd = browserHwnd;
                    await _ui.InvokeAsync(() => _overlay.Bubble(ok && host is not null ? host : "Hmm"));
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    return await LookAsync(result, ct).ConfigureAwait(false);
                }

                default:
                    return ($"Unknown action {name}.", null);
            }
        }
        finally
        {
            await _ui.InvokeAsync(AfterAction);
        }
    }

    private void TakeControl()
    {
        _choreographer.Clear();
        _pointingDone?.Stop();
        _pointingDone = null;
        StopChoreography();
        _overlay.Engine.GazeOverride = null;
        _overlay.SpeechTarget = null;
    }

    private void AfterAction()
    {
        _choreographer.HoldAfterAction(Now, 0.9);
        RequestHome();
    }

    private async Task FlyToAsync(Pt point, CancellationToken ct)
    {
        await _ui.InvokeAsync(() => _overlay.FlyTo(point));
        await Task.Delay(40, ct).ConfigureAwait(false); // next frame plans flight
        var waitSeconds = await _ui.InvokeAsync(() => _overlay.Engine.TimeToArrive(_overlay.CurrentClockNow));
        if (waitSeconds > 0)
            await Task.Delay(TimeSpan.FromSeconds(waitSeconds + 0.05), ct).ConfigureAwait(false);
    }

    private Task<(Pt Point, string Name)?> ResolveSpotAsync(JsonObject? args, string idKey, string xKey, string yKey) =>
        _ui.InvokeAsync<(Pt Point, string Name)?>(() =>
        {
            var id = TryGetString(args, idKey).Trim();
            if (!string.IsNullOrEmpty(id))
            {
                if (Snapshot?.Find(id) is { } target)
                    return (new Pt(target.Rect.MidX, target.Rect.MidY), target.Text);
                if (GridMath.TryParseSpotTarget(id, out var sx, out var sy))
                    return (GridMath.GridPoint(sx, sy, _overlay.ScreenBounds), "that spot");
            }
            if (TryGetDouble(args, xKey, out var gx) && TryGetDouble(args, yKey, out var gy))
                return (GridMath.GridPoint(gx, gy, _overlay.ScreenBounds), "that spot");
            return null;
        }).Task;

    private static bool TryGetBool(JsonObject? obj, string key)
    {
        var node = obj?[key];
        if (node is null) return false;
        try
        {
            if (node.GetValue<JsonElement>() is { } el)
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.True) return true;
                if (el.ValueKind == System.Text.Json.JsonValueKind.False) return false;
                if (el.ValueKind == System.Text.Json.JsonValueKind.String &&
                    bool.TryParse(el.GetString(), out var b))
                    return b;
            }
        }
        catch { /* fall through */ }
        return false;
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
