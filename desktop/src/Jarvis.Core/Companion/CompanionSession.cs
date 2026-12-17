using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Jarvis.Contracts.Audio;
using Jarvis.Contracts.Brain;
using Jarvis.Contracts.Capture;
using Jarvis.Contracts.Control;
using Jarvis.Contracts.Notch;
using Jarvis.Contracts.Overlay;
using Jarvis.Contracts.Speech;
using Jarvis.Core.Agents;
using Jarvis.Core.Cursor;
using Jarvis.Core.Drawing;
using Jarvis.Core.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jarvis.Core.Companion;

/// <summary>
/// One voice turn, end to end: listen while the key is held, transcribe, look at the screens, ask
/// the brain, then speak each sentence as soon as it is written and fly the cursor where it points.
/// Thread-safe: the key hook calls in from its own thread. A new press interrupts the current turn.
/// </summary>
public sealed partial class CompanionSession : IAsyncDisposable
{
    /// <summary>Keep recording briefly after release so the last word isn't clipped.</summary>
    private static readonly TimeSpan ReleaseTail = TimeSpan.FromMilliseconds(150);
    private const int MaxDriveSteps = 8;
    private static readonly TimeSpan DriveDecisionTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DriveStepPause = TimeSpan.FromMilliseconds(500);
    private const int MaxDriveRounds = 10;

    /// <summary>Failed steps in one task that get a fresh look and another try before it stops.</summary>
    private const int MaxSetbacks = 2;
    private static readonly TimeSpan DriveSettle = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan DriveShowTarget = TimeSpan.FromMilliseconds(700);

    private readonly CompanionServices _services;
    private readonly IOptionsMonitor<CompanionOptions> _options;
    private readonly IOptionsMonitor<CursorOptions> _cursorOptions;
    private readonly TimeProvider _time;
    private readonly ILogger<CompanionSession> _logger;
    private readonly Lock _gate = new();
    private Recording? _recording;
    private ReplyItem.FillForm? _formWanted; // the last cloud reply asked for the form to be filled here
    private Jarvis.Contracts.Browser.BrowserPage? _page; // the browser page the brain last saw (its element and tab ids)
    private string _copied = string.Empty; // what a copy step last copied (the extension keeps it too)
    private CancellationTokenSource? _turn;

    public CompanionSession(
        CompanionServices services,
        IOptionsMonitor<CompanionOptions> options,
        IOptionsMonitor<CursorOptions> cursorOptions,
        TimeProvider time,
        ILogger<CompanionSession> logger)
    {
        _services = services;
        _options = options;
        _cursorOptions = cursorOptions;
        _time = time;
        _logger = logger;
        services.Cursor.Clicked += OnCursorClicked;
    }

    /// <summary>Clicking the left-behind cursor talks hands-free: one click to start, another to finish.</summary>
    private void OnCursorClicked()
    {
        bool recording;
        lock (_gate)
        {
            recording = _recording is not null;
        }

        if (recording)
        {
            EndListening();
        }
        else
        {
            BeginListening();
        }
    }

    /// <summary>The push-to-talk key went down.</summary>
    public void BeginListening()
    {
        try
        {
            lock (_gate)
            {
                InterruptLocked();
                _recording = Recording.Start(_services.Microphone, _services.SpeechToText, Request(), _services.Cursor.ShowLevel, _logger);
                _ = EndIfStillRecordingAsync(_recording);
            }
        }
        catch (MicrophoneBlockedException)
        {
            ShowMicrophoneBlocked();
            return;
        }

        _services.Cursor.SetListening(true);

        _services.Notch.Show(new NotchState.Listening());
        _services.Sounds.Play(SoundEffect.ListenStart);
        LogListening();
    }

    /// <summary>The OS refused the microphone: say why, with a button to the switch.</summary>
    private void ShowMicrophoneBlocked()
    {
        _services.Cursor.SetListening(false);
        _services.Notch.Show(new NotchState.Response(
            MicrophoneBlockedException.Advice,
            [new NotchAction(MicrophoneBlockedException.SettingsLabel, OpenMicrophoneSettings), new NotchAction("Dismiss", () => _services.Notch.Show(NotchState.Idle))]));
    }

    private static void OpenMicrophoneSettings()
    {
        using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(MicrophoneBlockedException.SettingsPage) { UseShellExecute = true });
    }

    /// <summary>The longest recording (DESIGN-FACTS.md §4); hands-free and click-to-talk end here by themselves.</summary>
    internal TimeSpan MaxRecording { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>The push-to-talk key came up: answer what was said.</summary>
    public void EndListening()
    {
        CancellationToken token;
        Recording? recording;
        lock (_gate)
        {
            recording = _recording;
            _recording = null;
            if (recording is null)
            {
                return;
            }

            _turn = new CancellationTokenSource();
            token = _turn.Token;
        }

        _services.Cursor.SetListening(false);
        _services.Sounds.Play(SoundEffect.ListenEnd);
        _ = RunTurnAsync(recording, token);
    }

    /// <summary>Escape, or another key during the hold: drop everything and go quiet.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            InterruptLocked();
        }

        _services.Cursor.SetThinking(false);
        _services.Notch.Show(NotchState.Idle);
    }

    /// <summary>
    /// Downloads models on first run and starts every engine, so the first turn is quick. The notch
    /// shows the working light meanwhile, since a first run can take minutes.
    /// </summary>
    public async Task PrewarmAsync(CancellationToken cancellationToken)
    {
        _services.Notch.Show(new NotchState.Working());
        try
        {
            await Task.WhenAll(
                _services.Brain.PrewarmAsync(CompanionPrompt.Instructions, cancellationToken),
                _services.SpeechToText.PrewarmAsync(cancellationToken),
                _services.TextToSpeech.PrewarmAsync(cancellationToken)).ConfigureAwait(false);
            LogReady();
        }
        finally
        {
            _services.Notch.Show(NotchState.Idle);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Recording? recording;
        lock (_gate)
        {
            recording = _recording;
            _recording = null;
            _turn?.Cancel();
            _turn?.Dispose();
            _turn = null;
        }

        if (recording is not null)
        {
            await recording.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Does a task on the user's screen: the steps planned so far, then (while the brain says [MORE])
    /// a fresh look and the next steps, up to <see cref="MaxDriveRounds"/> rounds. The control border
    /// glows the whole time. With "ask every step" each step waits for Do it; with "ask once" one
    /// Take control prompt starts it and the user takes back by moving the mouse or pressing a key.
    /// Stop, Escape or a new question ends it; nothing is ever done unapproved.
    /// </summary>
    private async Task DriveTaskAsync(string question, List<ReplyItem.Act> steps, bool more, IReadOnlyList<CapturedScreen> screens, CancellationToken cancellationToken)
    {
        var askEachStep = _services.Privacy.AskEveryStep;
        if (!askEachStep && !await ApproveAsync(
                "Let Jarvis take control to do this? Move the mouse or press any key to take back.", "Take control", "No", cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _services.Notch.Show(new NotchState.Response("Okay, I won't."));
            }

            return;
        }

        using var control = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tookBack = 0;
        using var watch = askEachStep ? null : _services.Control.WatchForUser(() =>
        {
            Interlocked.Exchange(ref tookBack, 1);
            control.Cancel();
        });
        _services.Cursor.ShowControlBorder(true);
        var outcome = DriveOutcome.Done;
        var setbacks = 0;
        try
        {
            for (var round = 0; ; round++)
            {
                outcome = await RunStepsAsync(steps, screens, askEachStep, control.Token).ConfigureAwait(false);
                string? setback = null;
                if (outcome == DriveOutcome.Failed && setbacks++ < MaxSetbacks && round + 1 < MaxDriveRounds)
                {
                    // A step that didn't work isn't the end: look again and try another way.
                    setback = CompanionPrompt.StepFailed(_failedStep ?? "the last step", _failedWhy);
                }
                else if (outcome != DriveOutcome.Done || !more || round + 1 >= MaxDriveRounds)
                {
                    break;
                }

                // Look again once the screen has caught up, and ask for what's next.
                await Task.Delay(DriveSettle, _time, control.Token).ConfigureAwait(false);
                screens = await _services.ScreenCapture.CaptureAsync(control.Token).ConfigureAwait(false);
                _services.Privacy.Record(screens.Count, "Jarvis looked again while doing a task for you");
                _services.Notch.Show(new NotchState.Thinking(_services.Privacy.ShowWhenLooking ? "Looking at your screen" : null));
                var next = CompanionPrompt.DriveOn + setback + CompanionPrompt.ContinueTask(question, round + 1);
                if (_services.Browser.IsConnected && _services.Browser.IsBrowserInFront
                    && await _services.Browser.ReadPageAsync(control.Token).ConfigureAwait(false) is { } page)
                {
                    // The page changed (or another tab is in front): fresh ids for the next steps.
                    _services.Privacy.Record(0, "Read the page open in your browser");
                    next = Jarvis.Core.Assistant.OutboundScanner.Redact(CompanionPrompt.DescribePage(page)) + next;
                    _page = page;
                }

                (_, steps, more, _) = await AnswerAsync(_services.Brain, CompanionPrompt.Instructions, next, screens, _time.GetTimestamp(), typed: false, control.Token).ConfigureAwait(false);
                if (steps.Count == 0)
                {
                    break; // the brain says it's done (or can't go on); it already said why
                }
            }
        }
        catch (OperationCanceledException) when (control.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            outcome = DriveOutcome.Stopped; // the user took back control
        }
        finally
        {
            _services.Cursor.ShowControlBorder(false);
            _services.Cursor.ReturnToMouse();
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _services.Notch.Show(new NotchState.Response(Volatile.Read(ref tookBack) == 1
            ? "You took back control. I stopped there."
            : outcome switch
            {
                DriveOutcome.Done => "Done.",
                DriveOutcome.Declined => "Stopped. I didn't do the rest.",
                DriveOutcome.Failed => "I couldn't do one of the steps, so I stopped.",
                _ => "Stopped.",
            }));
    }

    /// <summary>One round's steps, in order; asks before each when <paramref name="askEachStep"/>.</summary>
    private async Task<DriveOutcome> RunStepsAsync(List<ReplyItem.Act> steps, IReadOnlyList<CapturedScreen> screens, bool askEachStep, CancellationToken cancellationToken)
    {
        var planned = steps.Take(MaxDriveSteps).ToList();
        for (var i = 0; i < planned.Count; i++)
        {
            var step = planned[i];
            var browser = IsBrowserStep(step.Kind);
            var pointer = !browser && step.Kind is not (ComputerActionKind.Type or ComputerActionKind.Key or ComputerActionKind.Open);
            var (x, y) = (0, 0);
            if (pointer)
            {
                if ((screens.ElementAtOrDefault(step.Screen - 1) ?? screens.FirstOrDefault()) is not { } screen)
                {
                    return DriveOutcome.Failed;
                }

                (x, y) = screen.ToDesktop(step.X, step.Y);
                _services.Cursor.PointAt(x, y, string.IsNullOrEmpty(step.Label) ? "here" : step.Label);
            }

            if (askEachStep)
            {
                var prefix = planned.Count > 1 ? $"Step {i + 1} of {planned.Count}: " : string.Empty;
                if (!await ApproveAsync($"{prefix}{DriveDescription.Of(step, NameOnPage)}?", "Do it", "Stop", cancellationToken).ConfigureAwait(false))
                {
                    return DriveOutcome.Declined;
                }
            }
            else
            {
                _services.Notch.Show(new NotchState.Thinking(DriveDescription.Of(step, NameOnPage)));
                await Task.Delay(pointer ? DriveShowTarget : DriveStepPause, _time, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _services.Cursor.ReturnToMouse();
            _failedWhy = null;
            var done = browser ? await BrowserStepAsync(step, cancellationToken).ConfigureAwait(false)
                : step.Kind == ComputerActionKind.Open && _services.Browser.IsConnected
                ? await _services.Browser.OpenAsync(step.Text ?? string.Empty, cancellationToken).ConfigureAwait(false)
                : _services.Control.Perform(new ComputerAction(step.Kind, x, y, step.Text));
            if (!done)
            {
                _failedStep = DriveDescription.Of(step, NameOnPage);
                return DriveOutcome.Failed;
            }

            LogDriveStep(step.Kind);
            await Task.Delay(DriveStepPause, _time, cancellationToken).ConfigureAwait(false);
        }

        return DriveOutcome.Done;
    }

    private static bool IsBrowserStep(ComputerActionKind kind) => kind is ComputerActionKind.Press or ComputerActionKind.Fill or ComputerActionKind.Copy
        or ComputerActionKind.Paste or ComputerActionKind.PageScroll or ComputerActionKind.TabSwitch or ComputerActionKind.TabClose;

    /// <summary>The step that just failed, in words, and why (when the browser said).</summary>
    private string? _failedStep;
    private string? _failedWhy;

    /// <summary>A page element or tab id in words, from the page the brain last saw.</summary>
    private string? NameOnPage(string id)
        => _page?.Elements?.FirstOrDefault(element => element.Id == id) is { } element ? $"{element.Label}{(element.Kind is "button" or "link" ? string.Empty : $" {element.Kind}")}"
            : _page?.Tabs?.FirstOrDefault(tab => tab.Id == id)?.Title;

    /// <summary>
    /// One browser step through the extension, on that exact element (never typed or clicked at the
    /// screen). The cursor flies to what it acted on. Why it failed is kept for the next look.
    /// </summary>
    private async Task<bool> BrowserStepAsync(ReplyItem.Act step, CancellationToken cancellationToken)
    {
        var action = step.Kind switch
        {
            ComputerActionKind.Press => "press",
            ComputerActionKind.Fill => "fill",
            ComputerActionKind.Copy => "copy",
            ComputerActionKind.Paste => "paste",
            ComputerActionKind.PageScroll => "scroll",
            ComputerActionKind.TabSwitch => "tab-switch",
            _ => "tab-close",
        };
        if (!_services.Browser.IsConnected
            || await _services.Browser.ActAsync(new Jarvis.Contracts.Browser.BrowserAct(action, step.Label, step.Text), cancellationToken).ConfigureAwait(false) is not { } result)
        {
            _failedWhy = "the browser didn't answer";
            return false;
        }

        if (result is { X: { } x, Y: { } y })
        {
            _services.Cursor.PointAt(x, y);
        }

        if (step.Kind == ComputerActionKind.Copy && result is { Done: true, Text: { } copied })
        {
            _copied = copied;
        }

        if (!result.Done)
        {
            _failedWhy = result.Reason;
            LogBrowserStepFailed(action, result.Reason ?? "unknown");
        }

        return result.Done;
    }

    /// <summary>Shows a question with two buttons in the notch; false for the second, cancellation or a minute's silence.</summary>
    private async Task<bool> ApproveAsync(string question, string yes, string no, CancellationToken cancellationToken)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = cancellationToken.Register(() => decision.TrySetResult(false));
        _services.Notch.Show(new NotchState.Response(question, [new NotchAction(yes, () => decision.TrySetResult(true)), new NotchAction(no, () => decision.TrySetResult(false))], KeepOnClickAway: true));
        var answered = await Task.WhenAny(decision.Task, Task.Delay(DriveDecisionTimeout, _time, CancellationToken.None)).ConfigureAwait(false);
        return answered == decision.Task && await decision.Task.ConfigureAwait(false);
    }

    private enum DriveOutcome
    {
        Done,
        Declined,
        Stopped,
        Failed,
    }

    private async Task EndIfStillRecordingAsync(Recording recording)
    {
        await Task.Delay(MaxRecording, _time).ConfigureAwait(false);
        bool same;
        lock (_gate)
        {
            same = ReferenceEquals(_recording, recording);
        }

        if (same)
        {
            EndListening();
        }
    }

    private void InterruptLocked()
    {
        _services.Drawing.Clear();
        _services.Cursor.SetListening(false);
        _turn?.Cancel();
        _turn?.Dispose();
        _turn = null;
        if (_recording is { } abandoned)
        {
            _recording = null;
            _ = abandoned.DisposeAsync().AsTask();
        }
    }

    private TranscriptionRequest Request()
    {
        var language = _options.CurrentValue.Language;
        return new TranscriptionRequest(string.IsNullOrWhiteSpace(language) ? null : language, []);
    }

    /// <summary>
    /// Double-tap Ctrl: with text selected in the app in front, Jarvis's actions for it (explain,
    /// summarise, save, ask); otherwise stop whatever is running and open the notch's text box.
    /// </summary>
    public void Compose()
    {
        if (_services.ReadSelection is { } read)
        {
            _ = ComposeOrSelectionAsync(read);
            return;
        }

        OpenComposer();
    }

    private void OpenComposer()
    {
        lock (_gate)
        {
            InterruptLocked();
        }

        _services.Cursor.SetThinking(false);
        _services.Sounds.Play(SoundEffect.ComposerOpen);
        _services.Notch.Show(new NotchState.Composing(
            text =>
            {
                _services.Sounds.Play(SoundEffect.ComposerSend);
                Ask(text);
            },
            () =>
            {
                _services.Sounds.Play(SoundEffect.ComposerClose);
                Cancel();
            },
            _services.History.Recent,
            pressed =>
            {
                // The talk pill works like the push-to-talk keys: hold, speak, let go.
                if (pressed)
                {
                    BeginListening();
                }
                else
                {
                    EndListening();
                }
            }));
    }

    /// <summary>A typed request: the same turn as a spoken one, without the microphone.</summary>
    /// <param name="withScreen">False: the request alone (a selection to explain): no screenshot, no page read.</param>
    public void Ask(string request, bool withScreen = true)
    {
        CancellationToken token;
        lock (_gate)
        {
            InterruptLocked();
            _turn = new CancellationTokenSource();
            token = _turn.Token;
        }

        _ = RespondAsync(request.Trim(), typed: true, token, withScreen);
    }

    /// <summary>Fills the browser's form from the vault (tray menu): the same as asking to.</summary>
    public void FillForm() => Ask("Fill this form");

    private async Task RunTurnAsync(Recording recording, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(ReleaseTail, _time, cancellationToken).ConfigureAwait(false);
            var request = (await recording.FinishAsync(cancellationToken).ConfigureAwait(false)).Trim();
            LogHeard(request);
            await RespondAsync(request, typed: false, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Interrupted while finishing the recording.
        }
        catch (Exception exception)
        {
            LogTurnFailed(exception);
            _services.Notch.Show(new NotchState.Response($"Sorry, I couldn't hear that: {exception.Message}"));
        }
        finally
        {
            await recording.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <param name="typed">A typed question (it gets a chime when the answer starts) rather than a spoken one.</param>
    private async Task RespondAsync(string request, bool typed, CancellationToken cancellationToken, bool withScreen = true)
    {
        var reason = typed ? "You typed a question" : "You asked by voice";
        var question = request;
        try
        {
            if (request.Length == 0)
            {
                _services.Notch.Show(NotchState.Idle);
                return;
            }

            var privacy = _services.Privacy;
            if (_services.Local is { } local && await AnswerOnThisPcAsync(local, request, typed, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            _services.Notch.Show(new NotchState.Thinking(privacy.ScreenAccess && privacy.ShowWhenLooking && withScreen ? "Looking at your screen" : null));
            _services.Cursor.SetThinking(true);
            var started = _time.GetTimestamp();
            IReadOnlyList<CapturedScreen> screens = [];
            if (privacy.ScreenAccess && withScreen)
            {
                screens = await _services.ScreenCapture.CaptureAsync(cancellationToken).ConfigureAwait(false);
                privacy.Record(screens.Count, reason);
                if (_services.Cursor.TakeHighlight() is { } highlight && CompanionPrompt.DescribeHighlight(highlight, screens) is { } marked)
                {
                    request = marked + request;
                }

                LogCaptured(screens.Count, _time.GetElapsedTime(started).TotalMilliseconds);
            }
            else
            {
                request = CompanionPrompt.ScreenOff + request;
            }

            // A browser in front and the extension paired: read that tab too (logged like a screenshot).
            if (withScreen && privacy.ScreenAccess && _services.BrowserOptions.CurrentValue.ReadPage && _services.Browser.IsConnected && _services.Browser.IsBrowserInFront
                && await _services.Browser.ReadPageAsync(cancellationToken).ConfigureAwait(false) is { } page)
            {
                privacy.Record(0, "Read the page open in your browser");
                request = Jarvis.Core.Assistant.OutboundScanner.Redact(CompanionPrompt.DescribePage(page)) + request;
                _page = page;
            }

            var mayDrive = privacy.ScreenAccess && privacy.LetJarvisDrive;
            if (mayDrive)
            {
                request = CompanionPrompt.DriveOn + request;
            }

            var (answer, steps, more, _) = await AnswerAsync(_services.Brain, CompanionPrompt.Instructions, request, screens, started, typed, cancellationToken).ConfigureAwait(false);
            _services.History.Add(question, answer);
            if (_formWanted is { } wanted && _services.Local is { } forms)
            {
                // Claude saw a form to fill: hand it back to this PC, where the vault is.
                _formWanted = null;
                privacy.Record(0, "Read the form in your browser and answered it on this PC");
                var fillIn = wanted.FillIn || TurnRouter.WantsFillIn(question);
                await forms.Forms.RunAsync(fillIn, cancellationToken, () => Ask(fillIn ? "Fill this form for me" : "Fill this form")).ConfigureAwait(false);
                return;
            }

            if (mayDrive && steps.Count > 0)
            {
                await DriveTaskAsync(question, steps, more, screens, cancellationToken).ConfigureAwait(false);
            }
            LogAnswered(_time.GetElapsedTime(started).TotalMilliseconds);

            var answered = _services.Notch.Current;
            await Task.Delay(TimeSpan.FromSeconds(_options.CurrentValue.CaptionSeconds), _time, cancellationToken).ConfigureAwait(false);
            _services.Notch.RestIfShowing(answered); // not a job's result or the home that came up meanwhile
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Interrupted by a new press or Escape; whoever interrupted owns the UI now.
        }
        catch (Exception exception)
        {
            LogTurnFailed(exception);
            _services.Notch.Show(new NotchState.Response($"Sorry, that didn't work: {exception.Message}"));
        }
        finally
        {
            _services.Cursor.SetThinking(false);
        }
    }

    /// <summary>
    /// Turns that stay on this PC: forms and vault questions always, everything else in private
    /// mode. False when the turn should go on to Claude after all: private mode's local model
    /// needed the screen and the user agreed to send a screenshot.
    /// </summary>
    private async Task<bool> AnswerOnThisPcAsync(LocalTurns local, string request, bool typed, CancellationToken cancellationToken)
    {
        var privacy = _services.Privacy;
        var browser = _services.Browser;

        // "When I say X, do Y": the brain turns Y into steps once; after that X runs here.
        if (local.Actions is not null && local.Workflows is { } workflows && Jarvis.Core.Assistant.Workflows.Teaching(request) is { } teaching)
        {
            await TeachWorkflowAsync(workflows, teaching.Phrase, teaching.What, request, typed, cancellationToken).ConfigureAwait(false);
            return true;
        }

        // A workflow phrase, or opening an app, a setting, a site or a search: done right here, no screenshot, no Claude.
        if (local.Actions is not null && await local.Actions.RunAsync(request, local.Workflows?.Taught ?? [], cancellationToken).ConfigureAwait(false) is { } done)
        {
            LogRoute(TurnRoute.Local);
            privacy.Record(0, "Done on this PC (opened something)");
            var (said, _, _, _) = await AnswerAsync(new SaidBrain(done.Said), string.Empty, request, [], _time.GetTimestamp(), typed, cancellationToken).ConfigureAwait(false);
            _services.History.Add(request, said);
            if (done.Next.Count > 0)
            {
                // What people usually do next there, one tap each (deep links: still no Claude).
                _services.Notch.Show(new NotchState.Response(said, [.. done.Next.Select(next => new NotchAction(next.Label, () => local.Actions.Follow(next)))]));
            }
            else
            {
                var shown = _services.Notch.Current;
                await Task.Delay(TimeSpan.FromSeconds(2), _time, cancellationToken).ConfigureAwait(false);
                _services.Notch.RestIfShowing(shown);
            }

            return true;
        }

        var route = TurnRouter.Route(request, privacy.PrivateMode, browser.IsBrowserInFront);

        // Misheard ("feel this farm")? If it sounds form-ish and the page in front has a form, it's that.
        if (route is TurnRoute.Cloud or TurnRoute.Local && !TurnRouter.AsksAdvice(request) && browser.IsConnected && browser.IsBrowserInFront && TurnRouter.MightMeanForm(request)
            && await browser.ReadFormAsync(cancellationToken).ConfigureAwait(false) is { Questions.Count: > 0 })
        {
            route = TurnRoute.Form;
        }

        // The keyword router can miss a request that belongs on this PC. A password or key about to go
        // to Claude is the one thing worth stopping to ask about (the text itself is never logged).
        if (route == TurnRoute.Cloud && Jarvis.Core.Assistant.OutboundScanner.Scan(request) is { Count: > 0 } found)
        {
            LogSecretFound(string.Join(',', found));
            // "Yes" is the risky choice, so a timeout, Escape or a click away all end up private.
            route = await ApproveAsync(
                "That looks like it has a password or key in it. Send it to Claude?", "Send anyway", "Keep on this PC", cancellationToken).ConfigureAwait(false)
                ? TurnRoute.Cloud
                : TurnRoute.Local;
        }

        LogRoute(route);
        switch (route)
        {
            case TurnRoute.Cloud:
                return false;

            case TurnRoute.Form:
                privacy.Record(0, "Read the form in your browser and answered it on this PC");
                var fillIn = TurnRouter.WantsFillIn(request);
                await local.Forms.RunAsync(fillIn, cancellationToken, () => Ask(fillIn ? "Fill this form for me" : "Fill this form")).ConfigureAwait(false);
                return true;

            case TurnRoute.CalendarAdd:
                await AddEventAsync(local, request, cancellationToken).ConfigureAwait(false);
                return true;

            case TurnRoute.TaskAdd when !local.Vault.IsConnected:
                _services.Notch.Show(new NotchState.Response("Adding tasks needs your vault, and Jarvis isn't connected to it yet. Connect it in Settings → Vault."));
                return true;

            case TurnRoute.TaskAdd:
                await AddTaskAsync(local, request, cancellationToken).ConfigureAwait(false);
                return true;

            case TurnRoute.Remember when !local.Vault.IsConnected:
                _services.Notch.Show(new NotchState.Response("Remembering things needs your vault, and Jarvis isn't connected to it yet. Connect it in Settings → Vault."));
                return true;

            case TurnRoute.Remember:
                await RememberAsync(local, request, cancellationToken).ConfigureAwait(false);
                return true;

            case TurnRoute.Vault when !local.Vault.IsConnected:
                _services.Notch.Show(new NotchState.Response("That needs your vault, and Jarvis isn't connected to it yet. Connect it in Settings → Vault."));
                return true;
        }

        var vault = route is TurnRoute.Vault or TurnRoute.Calendar; // answered from the user's own data, never the screen
        privacy.Record(0, route switch
        {
            TurnRoute.Calendar => "Answered from your calendar on this PC",
            TurnRoute.Vault => "Answered from your vault on this PC",
            _ => "Answered on this PC (private mode)",
        });
        _services.Notch.Show(new NotchState.Thinking(route switch { TurnRoute.Calendar => "Checking your calendar", TurnRoute.Vault => "Looking in your vault", _ => null }));
        _services.Cursor.SetThinking(true);
        var started = _time.GetTimestamp();
        var (answer, _, _, needScreen) = vault
            ? await AnswerAsync(route == TurnRoute.Calendar ? local.Calendar : local.VaultBrain, string.Empty, request, [], started, typed, cancellationToken).ConfigureAwait(false)
            : await AnswerAsync(local.LocalBrain, CompanionPrompt.PrivateInstructions, request, [], started, typed, cancellationToken).ConfigureAwait(false);
        _services.Cursor.SetThinking(false);
        if (needScreen && !vault)
        {
            if (privacy.ScreenAccess && await ApproveAsync(
                    "Private mode is on, and this needs a look at your screen. Only Claude can see images: send it a screenshot for this question?", "Send to Claude", "No", cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            answer = "Okay, I kept it on this PC. Tell me what you see and I'll help from that.";
            _services.Notch.Show(new NotchState.Response(answer));
        }

        _services.History.Add(request, answer);
        if (route == TurnRoute.Calendar && Jarvis.Core.Proactive.CalendarWeb.From(local.CalendarAddress?.Invoke()) is { } web)
        {
            // In case the answer isn't enough: the calendar itself, on that day. Stays until closed.
            var (day, _, _) = Jarvis.Core.Proactive.CalendarBrain.Days(request, TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone));
            var link = web.Day(day);
            _services.Notch.Show(new NotchState.Response(answer, [new NotchAction($"Open {web.Name}", () => OpenLink(link))]));
            return true;
        }

        var answered = _services.Notch.Current;
        await Task.Delay(TimeSpan.FromSeconds(_options.CurrentValue.CaptionSeconds), _time, cancellationToken).ConfigureAwait(false);
        _services.Notch.RestIfShowing(answered);
        return true;
    }

    /// <summary>
    /// "Add lunch with Sam tomorrow at 1 to my calendar": the brain reads it into an event (the
    /// local one in private mode; a plain reading of the date and time if its reply isn't usable),
    /// the user checks and edits it in the notch, and only Add puts it in. Until Jarvis signs in to
    /// the calendar itself, that opens the calendar's own new-event page filled in, to save there.
    /// </summary>
    private async Task AddEventAsync(LocalTurns local, string request, CancellationToken cancellationToken)
    {
        var privacy = _services.Privacy;
        var now = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone);
        _services.Notch.Show(new NotchState.Thinking("Reading the event"));
        var brain = privacy.PrivateMode ? local.LocalBrain : _services.Brain;
        var reply = new StringBuilder();
        try
        {
            await foreach (var brainEvent in brain.RunTurnAsync(new BrainTurn(Jarvis.Core.Proactive.CalendarDraft.Instructions(now), request, []), cancellationToken).ConfigureAwait(false))
            {
                if (brainEvent is BrainEvent.TextDelta delta)
                {
                    reply.Append(delta.Text);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTurnFailed(exception); // the plain reading below still gives the user something to check
        }

        var draft = Jarvis.Core.Proactive.CalendarDraft.Parse(reply.ToString(), now) ?? Jarvis.Core.Proactive.CalendarDraft.Guess(request, now);
        var web = Jarvis.Core.Proactive.CalendarWeb.From(local.CalendarAddress?.Invoke());
        if (web is null)
        {
            _services.Notch.Show(new NotchState.Response("To add events, first connect your calendar: paste its secret iCal address in Settings → Proactive."));
            return;
        }

        // Signed in to Google? Then Add puts it straight in; otherwise the calendar's own page, filled in.
        var google = local.Google?.AccountFor(web);
        var destination = google is not null ? $"Google Calendar ({google}), added directly" : web.Account is { } account ? $"{web.Name} ({account})" : web.Name;
        var decision = new TaskCompletionSource<Jarvis.Contracts.Calendar.CalendarEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = cancellationToken.Register(() => decision.TrySetResult(null));
        _services.Notch.Show(new NotchState.EventDraft(draft, destination, chosen => decision.TrySetResult(chosen), () => decision.TrySetResult(null)));
        if (await decision.Task.ConfigureAwait(false) is not { } chosen)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _services.Notch.Show(new NotchState.Response("Okay, I didn't add it."));
            }

            return;
        }

        string? problem = null;
        if (google is not null)
        {
            try
            {
                _services.Notch.Show(new NotchState.Thinking("Adding it to your calendar"));
                var page = await local.Google!.AddAsync(google, chosen, _time.LocalTimeZone, cancellationToken).ConfigureAwait(false);
                privacy.Record(0, $"Added an event to Google Calendar ({google})");
                var added = $"Added {Jarvis.Core.Proactive.CalendarDraft.Describe(chosen)} to Google Calendar ({google}).";
                _services.History.Add(request, added);
                _services.Notch.Show(new NotchState.Response(added, [new NotchAction("Open it", () => OpenLink(page))]));
                return;
            }
            catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException)
            {
                problem = exception.Message; // falls back to the new-event page below, so nothing is lost
            }
        }

        if (web.NewEvent(chosen) is not { } link)
        {
            _services.Notch.Show(new NotchState.Response($"{web.Name} can't take a new event from Jarvis yet. Add {Jarvis.Core.Proactive.CalendarDraft.Describe(chosen)} there.", [new NotchAction($"Open {web.Name}", () => OpenLink(web.Day(chosen.Start)))]));
            return;
        }

        OpenLink(link);
        privacy.Record(0, "Opened a new event in your calendar, filled in");
        var said = $"{(problem is null ? string.Empty : $"Google Calendar didn't take it directly ({problem}). ")}Opened {web.Name} with {Jarvis.Core.Proactive.CalendarDraft.Describe(chosen)} filled in. Press Save there to add it.";
        _services.History.Add(request, said);
        _services.Notch.Show(new NotchState.Response(said, [new NotchAction("Open it again", () => OpenLink(link))]));
    }

    /// <summary>
    /// "Add a task: renew passport": read by a pattern, confirmed in the notch, then appended to the
    /// vault's task list through jv-api (versioned, so phones sync it). No model sees the text.
    /// </summary>
    private async Task AddTaskAsync(LocalTurns local, string request, CancellationToken cancellationToken)
    {
        if (Jarvis.Core.Vault.TaskInbox.Parse(request) is not { } task)
        {
            _services.Notch.Show(new NotchState.Response("I didn't catch the task. Try: add a task, renew my passport."));
            return;
        }

        if (!await ApproveAsync($"Add to your vault tasks: {task}", "Add", "Cancel", cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _services.Notch.Show(new NotchState.Response("Okay, I didn't add it."));
            }

            return;
        }

        try
        {
            _services.Notch.Show(new NotchState.Thinking("Adding the task"));
            var existing = await local.Vault.ReadFileAsync(Jarvis.Core.Vault.TaskInbox.Path, cancellationToken).ConfigureAwait(false);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone).DateTime);
            await local.Vault.WriteFileAsync(Jarvis.Core.Vault.TaskInbox.Path, Jarvis.Core.Vault.TaskInbox.Append(existing, task, today), cancellationToken).ConfigureAwait(false);
            await local.Vault.ReindexAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Jarvis.Contracts.Vault.VaultException or HttpRequestException)
        {
            _services.Notch.Show(new NotchState.Response($"I couldn't add it: {exception.Message}"));
            return;
        }

        _services.Privacy.Record(0, "Added a task to your vault on this PC");
        var said = $"Added to your tasks: {task}";
        _services.History.Add(request, said);
        _services.Notch.Show(new NotchState.Response(said));
    }

    /// <summary>
    /// "My mom's name is Sunita": the vault's brain picks where it belongs in About me (someone in the
    /// user's life gets their own file under Profile/people, which grows each time they come up), the
    /// user confirms in the notch, and it is appended through jv-api and reindexed so the next question
    /// finds it. Never Claude.
    /// </summary>
    private async Task RememberAsync(LocalTurns local, string request, CancellationToken cancellationToken)
    {
        if (TurnRouter.RememberThis(request) is not { } fact)
        {
            return;
        }

        string path;
        try
        {
            _services.Notch.Show(new NotchState.Thinking("Finding where that belongs"));
            path = await local.Vault.PlaceFactAsync(fact, cancellationToken).ConfigureAwait(false) ?? ProfileNotes.Traits;
        }
        catch (Exception exception) when (exception is Jarvis.Contracts.Vault.VaultException or HttpRequestException)
        {
            _services.Notch.Show(new NotchState.Response(exception.Message));
            return;
        }

        if (!await ApproveAsync($"Remember in About me → {ProfileNotes.Title(path)}: {fact}", "Remember", "Cancel", cancellationToken).ConfigureAwait(false))
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _services.Notch.Show(new NotchState.Response("Okay, I didn't save it."));
            }

            return;
        }

        try
        {
            _services.Notch.Show(new NotchState.Thinking("Remembering"));
            var existing = await local.Vault.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
            await local.Vault.WriteFileAsync(path, ProfileNotes.Add(existing, fact, path), cancellationToken).ConfigureAwait(false);
            await local.Vault.ReindexAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Jarvis.Contracts.Vault.VaultException or HttpRequestException)
        {
            _services.Notch.Show(new NotchState.Response($"I couldn't save it: {exception.Message}"));
            return;
        }

        _services.Privacy.Record(0, "Saved something about you to your vault on this PC");
        var said = $"Got it. Saved under {ProfileNotes.Title(path)}.";
        _services.History.Add(request, said);
        _services.Notch.Show(new NotchState.Response(said));
    }

    /// <summary>Learns a workflow: the brain (local in private mode) writes its steps once, and they're kept.</summary>
    private async Task TeachWorkflowAsync(Jarvis.Core.Assistant.IWorkflowStore workflows, string phrase, string what, string request, bool typed, CancellationToken cancellationToken)
    {
        _services.Notch.Show(new NotchState.Thinking("Learning that"));
        var brain = _services.Privacy.PrivateMode && _services.Local is { } local ? local.LocalBrain : _services.Brain;
        var reply = new StringBuilder();
        try
        {
            await foreach (var brainEvent in brain.RunTurnAsync(new BrainTurn(Jarvis.Core.Assistant.Workflows.TeachingInstructions, what, []), cancellationToken).ConfigureAwait(false))
            {
                if (brainEvent is BrainEvent.TextDelta delta)
                {
                    reply.Append(delta.Text);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTurnFailed(exception);
        }

        string said;
        if (Jarvis.Core.Assistant.Workflows.ParseSteps(reply.ToString()) is { } steps)
        {
            workflows.Save(new Jarvis.Core.Assistant.Workflow([phrase], steps, $"On it: {phrase}."));
            said = $"Got it. When you say \"{phrase}\", I'll do that right here, without looking at your screen.";
        }
        else
        {
            said = "I couldn't turn that into steps I can do by myself. Try plainer steps, like \"open Spotify liked songs and press play\".";
        }

        var (shown, _, _, _) = await AnswerAsync(new SaidBrain(said), string.Empty, request, [], _time.GetTimestamp(), typed, cancellationToken).ConfigureAwait(false);
        _services.History.Add(request, shown);
    }

    /// <summary>A web page, in the browser Jarvis works with if it's connected, else the default one.</summary>
    private void OpenLink(string url)
    {
        if (_services.Browser.IsConnected)
        {
            _ = _services.Browser.OpenAsync(url, CancellationToken.None);
        }
        else
        {
            _services.Control.Perform(new ComputerAction(ComputerActionKind.Open, 0, 0, url));
        }
    }

    /// <returns>The answer as captioned (what was said, without tags or drawings), any mouse/keyboard steps, and whether the brain needs the screen.</returns>
    private async Task<(string Answer, List<ReplyItem.Act> Steps, bool More, bool NeedScreen)> AnswerAsync(
        IAssistantBrain brain, string instructions, string request, IReadOnlyList<CapturedScreen> screens, long started, bool typed, CancellationToken cancellationToken)
    {
        var images = screens
            .Select((screen, index) => new LabeledImage(
                CompanionPrompt.DescribeScreen(index + 1, screens.Count, screen.Image.Width, screen.Image.Height, screen.Image.HasCursor),
                screen.Image.Jpeg))
            .ToList();
        var turn = new BrainTurn(instructions, request, images);

        var lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var speaking = SpeakAsync(lines.Reader, cancellationToken);
        var parser = new ReplyParser();
        var captions = new StringBuilder();
        var raw = new StringBuilder();
        var steps = new List<ReplyItem.Act>();
        var more = false;
        var needScreen = false;

        try
        {
            await foreach (var brainEvent in brain.RunTurnAsync(turn, cancellationToken).ConfigureAwait(false))
            {
                if (brainEvent is BrainEvent.TextDelta delta)
                {
                    raw.Append(delta.Text);
                    Handle(parser.Feed(delta.Text));
                }
            }

            Handle(parser.Complete());
            LogReply(raw.ToString());
        }
        finally
        {
            lines.Writer.TryComplete();
        }

        await speaking.ConfigureAwait(false);
        return (captions.ToString(), steps, more, needScreen);

        void Handle(IReadOnlyList<ReplyItem> items)
        {
            foreach (var item in items)
            {
                switch (item)
                {
                    case ReplyItem.Line line:
                        if (captions.Length == 0)
                        {
                            _services.Cursor.SetThinking(false);
                            LogFirstSentence(_time.GetElapsedTime(started).TotalMilliseconds);
                            if (typed)
                            {
                                _services.Sounds.Play(SoundEffect.AnswerReady);
                            }

                        }

                        captions.Append(captions.Length == 0 ? string.Empty : " ").Append(line.Text);
                        _services.Notch.Show(new NotchState.Response(captions.ToString()));
                        lines.Writer.TryWrite(line.Text);
                        break;

                    case ReplyItem.Drawing drawing:
                        var target = screens.ElementAtOrDefault(drawing.Script.Screen - 1) ?? screens.FirstOrDefault();
                        if (target is not null && drawing.Script.Commands.Count > 0)
                        {
                            var ink = CursorColor.Parse(_cursorOptions.CurrentValue.Color);
                            _services.Drawing.Show(SceneBuilder.Build(drawing.Script, target, ink, (float)target.Scale, Random.Shared.Next()));
                            _services.Sounds.Play(SoundEffect.Drawing);
                        }

                        break;

                    case ReplyItem.Act step:
                        steps.Add(step);
                        break;

                    case ReplyItem.More:
                        more = true;
                        break;

                    case ReplyItem.NeedScreen:
                        needScreen = true;
                        break;

                    case ReplyItem.FillForm form when !TurnRouter.AsksAdvice(turn.UserText):
                        _formWanted = form; // a question about the form is answered, not filled
                        break;

                    case ReplyItem.Delegate job:
                        _services.Agents.Start(job.Brief);
                        break;

                    case ReplyItem.Recurring recurring when RoutineSchedule.IsValid(recurring.Schedule):
                        _services.Routines.Add(new Routine(Guid.NewGuid().ToString("N"), recurring.Schedule, recurring.Brief, _time.GetUtcNow(), null));
                        break;

                    case ReplyItem.Recurring recurring:
                        LogBadSchedule(recurring.Schedule);
                        break;

                    case ReplyItem.Point point:
                        var screen = screens.ElementAtOrDefault(point.Screen - 1) ?? screens.FirstOrDefault();
                        if (screen is not null)
                        {
                            var (x, y) = screen.ToDesktop(point.X, point.Y);
                            _services.Cursor.PointAt(x, y, point.Label);
                        }

                        break;
                }
            }
        }
    }

    private Task SpeakAsync(ChannelReader<string> lines, CancellationToken cancellationToken)
    {
        var tts = _services.TextToSpeech;
        var style = new SpeechStyle(_options.CurrentValue.Voice, _options.CurrentValue.Speed);
        return _services.Player.PlayAsync(Synthesize(lines, tts, style, cancellationToken), tts.OutputFormat, cancellationToken);

        static async IAsyncEnumerable<ReadOnlyMemory<byte>> Synthesize(
            ChannelReader<string> lines,
            ITextToSpeech tts,
            SpeechStyle style,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var line in lines.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await foreach (var chunk in tts.SynthesizeAsync(line, style, cancellationToken).ConfigureAwait(false))
                {
                    yield return chunk;
                }
            }
        }
    }

    // Who answered, never what was asked.
    [LoggerMessage(Level = LogLevel.Information, Message = "A question headed for Claude contained: {Kinds}")]
    private partial void LogSecretFound(string kinds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Turn routed to {Route}")]
    private partial void LogRoute(Jarvis.Core.Vault.TurnRoute route);

    [LoggerMessage(Level = LogLevel.Information, Message = "Browser step {Action} failed: {Reason}")]
    private partial void LogBrowserStepFailed(string action, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Did an approved {Kind} step")]
    private partial void LogDriveStep(ComputerActionKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored a routine with an unknown schedule: {Schedule}")]
    private partial void LogBadSchedule(string schedule);

    [LoggerMessage(Level = LogLevel.Information, Message = "Captured {Count} screen(s) in {Milliseconds:F0} ms")]
    private partial void LogCaptured(int count, double milliseconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "First sentence ready {Milliseconds:F0} ms after release")]
    private partial void LogFirstSentence(double milliseconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Answer finished speaking {Milliseconds:F0} ms after release")]
    private partial void LogAnswered(double milliseconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reply: {Reply}")]
    private partial void LogReply(string reply);

    [LoggerMessage(Level = LogLevel.Information, Message = "Engines ready")]
    private partial void LogReady();

    [LoggerMessage(Level = LogLevel.Information, Message = "Listening")]
    private partial void LogListening();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Heard: \"{Request}\"")]
    private partial void LogHeard(string request);

    [LoggerMessage(Level = LogLevel.Error, Message = "Voice turn failed")]
    private partial void LogTurnFailed(Exception exception);
}

/// <summary>Everything a voice turn talks to, grouped so the session's constructor stays readable.</summary>
public sealed record CompanionServices(
    IMicrophone Microphone,
    ISpeechToText SpeechToText,
    IScreenCapture ScreenCapture,
    IAssistantBrain Brain,
    ITextToSpeech TextToSpeech,
    IAudioPlayer Player,
    ICursorOverlay Cursor,
    IScreenDrawing Drawing,
    INotchPresenter Notch,
    IAgentJobs Agents,
    ISoundEffects Sounds,
    IRoutineStore Routines,
    ScreenPrivacy Privacy,
    ConversationLog History,
    IComputerControl Control,
    Jarvis.Contracts.Browser.IBrowserLink Browser,
    IOptionsMonitor<BrowserOptions> BrowserOptions,
    LocalTurns? Local = null,
    Func<CancellationToken, Task<Jarvis.Contracts.Text.TextSelection?>>? ReadSelection = null);

/// <summary>What answers on this PC: the vault (its brain and form filling) and the local model for private mode.</summary>
/// <param name="Calendar">Answers calendar questions from the iCal feed (<see cref="Jarvis.Core.Proactive.CalendarBrain"/>).</param>
/// <param name="CalendarAddress">The calendar's iCal address from Settings, for its web page and new events.</param>
/// <param name="Google">Jarvis's own Google sign-in: adds events straight to Google Calendar when an account is connected.</param>
/// <param name="Actions">Opening apps, settings, sites and searches on this PC, before any brain is asked.</param>
/// <param name="Workflows">The user's taught workflows ("when I say X…").</param>
public sealed record LocalTurns(Jarvis.Contracts.Vault.IVault Vault, IAssistantBrain VaultBrain, IAssistantBrain LocalBrain, FormFiller Forms, IAssistantBrain Calendar, Func<string>? CalendarAddress = null, Jarvis.Core.Google.GoogleCalendar? Google = null, Jarvis.Core.Assistant.LocalActions? Actions = null, Jarvis.Core.Assistant.IWorkflowStore? Workflows = null);

/// <summary>A reply already known (a local action's "Opened Spotify."), spoken and shown like any answer.</summary>
internal sealed class SaidBrain(string text) : IAssistantBrain
{
    public async IAsyncEnumerable<BrainEvent> RunTurnAsync(BrainTurn turn, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield return new BrainEvent.TextDelta(text);
        yield return new BrainEvent.Completed();
    }
}
