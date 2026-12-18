using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// The main window, laid out 1:1 with MainActivity's MainScreen: layered
/// ambient background (AirBackground), header with drawer button, wordmark
/// and status chip, the update banner, the big state word, the floating
/// power ring and its action label. The bottom panel and drawer land in the
/// following passes.
/// </summary>
public sealed class MainForm : Form
{
    private VpnState _state = AppState.State;
    private ChainState _chain = AppState.Chain;

    // The state color and the subline color animate over 450ms
    // (animateColorAsState(sc, tween(450))).
    private Color _scCurrent;
    private Color _scFrom;
    private Color _scTo;
    private Color _subCurrent;
    private Color _subFrom;
    private Color _subTo;
    private long _colorStart;
    private bool _tweening;

    // Background halo pulse: 0.5→1→0.5 over 2×2600ms while connecting,
    // resting at 0.5 otherwise (rememberActiveLoop, resting = from).
    private long _pulseStart;
    private const int PulseDuration = 2600;

    // Ring loops: rotation 0→360 over 9000ms (restart) and breathe
    // 1→1.035 over 2400ms while connecting; halo pulse 0.55→1 over 2200ms
    // while the halo is lit, resting at 0.78.
    private long _rotStart;
    private long _breathStart;
    private long _ringPulseStart;
    private const int RotDuration = 9000;
    private const int BreathDuration = 2400;
    private const int RingPulseDuration = 2200;

    // Bootstrap peak: max transport percent seen this connect, cleared as
    // soon as the connect ends (peakPct, MainActivity 1181).
    private int _peak;
    private bool _wasConnecting;
    private bool _wasConnectingFolded;
    private bool _wasGlow;

    private RectangleF _menuRect;
    private RectangleF _ringRect;
    private RectangleF _bannerRect;
    private bool _noticeOpen;
    private bool _closeNoticeOpen;
    // A "send the log" prompt can be raised from an engine thread at any time.
    // One is queued at most (the newest error wins) and shown once no other
    // modal owns the message loop.
    private ErrorReport? _pendingReport;
    private bool _reportOpen;

    // Bottom-panel action pills. They are painted by this form rather than
    // laid out as child controls. A child owns its own window above the
    // drawer's, so an open (or still-closing) drawer could never cover it, and
    // a child first shown while this form's own paint is clipped by that
    // drawer never receives a first paint and stays a black rectangle.
    // Painting them here keeps the drawer's window above them by construction
    // and re-lays them from ClientSize on every frame, so a resize cannot
    // leave them at stale coordinates either. This is the Android
    // BottomPanel's pills, one paint pass instead of two controls.
    private RectangleF _pillActionRect;
    private RectangleF _pillDisconnectRect;
    private RectangleF _transportCardRect;
    private bool _pillsEnabled = true;
    private bool _proxyLive;

    // Android's BottomPanel is never taller than a third of the screen and
    // scrolls when the stack needs more: the wheel offset, the overflow it is
    // clamped to, and the top of the visible third (MainActivity 2619).
    private float _panelScroll;
    private float _panelOverflow;
    private float _panelTop;

    // A modal child (the chain sheet or a dialog) owns the message loop while it
    // is up: the 60fps animation pauses and state notices are held until it
    // closes, so the modal loop is not crowded out and no second modal can open
    // under the first one.
    private bool _modalChildOpen;

    // Minimize sends the window to the tray; this keeps the restore path clear.
    private bool _hidingToTray;

    // The control drawer: a child window, so it always draws over the pills
    // this form paints.
    private readonly DrawerPanel _drawer = new();

    // Tray/toast surface (Android foreground notification equivalent).
    private readonly TrayIcon _tray;
    private ReleaseChecker.ReleaseNotice? _pendingRelease;

    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 16 };

    public MainForm()
    {
        Text = "DeltaTor";
        BackColor = DeltaTorTheme.Bg;
        StartPosition = FormStartPosition.CenterScreen;
        // 450x700 launch size; resizable down to 400x560.
        ClientSize = new Size(450, 700);
        MinimumSize = new Size(400, 560);
        KeyPreview = true;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        // Every painted region is laid out from the client size on each paint,
        // so a resize must invalidate the whole surface: without ResizeRedraw
        // only the strip Windows newly exposed repaints and the ring, cards
        // and pills stay at their old coordinates while the window changes
        // shape — the scrambled content seen while dragging an edge.
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        _scCurrent = _scFrom = _scTo = UiHelpers.StateColor(_state);
        _subCurrent = _subFrom = _subTo = SubColor(_state);

        Controls.Add(_drawer);
        // The drawer is a child window and covers the painted pills; this
        // repaint puts them back once it has been hidden.
        _drawer.Closed += () => Invalidate();
        // The chain card moved into the drawer; the drawer closes itself and
        // then this runs, so its notice/sheet is never stacked over it.
        _drawer.ChainTap += ChainCardTap;

        if (TrayIcon.LoadAppIcon() is { } appIcon) Icon = appIcon;
        _tray = new TrayIcon(this);
        _tray.DisconnectRequested += () => Task.Run(BridgeRace.Disconnect);
        _tray.StopVpnRequested += () => Task.Run(BridgeRace.StopVpn);
        _tray.StartVpnRequested += () =>
        {
            Task.Run(ConnectCounter.CountConnect);
            Task.Run(BridgeRace.StartVpn);
        };
        BridgeRace.NotificationChanged += OnEngineNotification;
        ReleaseChecker.NotificationRaised += OnReleaseNotice;
        LogReporter.Raised += OnErrorReport;
        _tray.UpdateMenu(_state);

        _tick.Tick += (_, _) => AnimationFrame();

        AppState.Changed += OnStateChanged;
        FormClosed += (_, _) =>
        {
            AppState.Changed -= OnStateChanged;
            BridgeRace.NotificationChanged -= OnEngineNotification;
            ReleaseChecker.NotificationRaised -= OnReleaseNotice;
            LogReporter.Raised -= OnErrorReport;
            _tray.Dispose();
            _tick.Stop();
            _tick.Dispose();
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_pendingRelease is { } pending)
        {
            _pendingRelease = null;
            _tray.ShowRelease(pending);
        }
        // A crash from the previous run could not be shown while the process was
        // dying, so its persisted log is turned into a report now, when the
        // window exists. RefreshFromState below shows it once no modal is up. A
        // report already queued during startup keeps its place when there is no
        // crash to show.
        if (LogReporter.ConsumePendingCrash() is { } crash) _pendingReport = crash;
        RefreshFromState();

        // The first-run network check is no longer offered from here: it runs as its
        // own top-level window before this form exists (Program.Main), so it never
        // appears over a main window. See WarmupDialog and Program.

        // Last of the first-run asks, and only after the notices above are done
        // with, so it never stacks on top of one. There is no installer-side way
        // to pin the app (see TaskbarPin), so the app asks - once, and only when
        // Windows says pinning is allowed at all.
        BeginInvoke(PinOfferIfDue);
    }

    /// <summary>
    /// Ask Windows to pin DeltaTor to the taskbar, once, on the first run.
    ///
    /// No app-side dialog: Windows puts up its own confirmation and the user
    /// answers there, so a second "shall we ask Windows?" prompt in between is
    /// only a redundant click. The offer is skipped entirely when the taskbar
    /// forbids pinning or the app is already pinned, and a refusal is recorded
    /// so the question never comes back (a declined request leaves it unset, so
    /// a policy that blocked it can succeed on a later launch).
    /// </summary>
    private void PinOfferIfDue()
    {
        if (Config.PinOfferShown) return;
        if (!TaskbarPin.CanOffer()) return;
        _ = PinOfferAsync();
    }

    private async Task PinOfferAsync()
    {
        // Both the pinned check and Windows' consent dialog need a foreground
        // window, and it has to have settled first or the request is refused.
        await Task.Delay(600);
        Activate();
        if (await TaskbarPin.IsPinnedAsync())
        {
            Config.PinOfferShown = true;
            return;
        }

        if (await TaskbarPin.RequestAsync()) Config.PinOfferShown = true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // The system caption is the one piece of chrome this owner-drawn
        // window cannot paint itself; DWM paints it dark to match.
        DarkTitleBar.Apply(Handle);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // Minimizing sends the window to the tray instead of the taskbar: the
        // app keeps running in the background with its notification, and the
        // tray icon is the way back in. Android's foreground service behaves
        // the same way, so the two platforms agree here.
        if (WindowState == FormWindowState.Minimized && !_hidingToTray)
        {
            _hidingToTray = true;
            Hide();
            ShowInTaskbar = false;
            return;
        }
        if (WindowState != FormWindowState.Minimized) _hidingToTray = false;

        _drawer.SetBounds(0, 0, ClientSize.Width, ClientSize.Height);
        // ResizeRedraw covers the live-drag case; this also re-lays the
        // screen (and the pill bounds set during PaintBottomPanel) on
        // maximize/restore and programmatic size changes.
        Invalidate();
    }

    /// <summary>
    /// Hold the close button while the engine still has work to do. Windows
    /// shutdown, Task Manager and Application.Exit keep their right to end
    /// the process; only a user close is turned into the stop-first notice.
    /// </summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        var userClose = e.CloseReason is CloseReason.UserClosing or CloseReason.None;
        if (userClose && EngineActive())
        {
            e.Cancel = true;
            // A notice or another modal already owns the message loop; the
            // user can close again once it is dismissed. Queue the dialog so
            // it opens after this close message has been handled.
            if (!_closeNoticeOpen && !_noticeOpen && !_modalChildOpen)
            {
                _closeNoticeOpen = true;
                try
                {
                    BeginInvoke(ShowCloseBlockedNotice);
                }
                catch (InvalidOperationException)
                {
                    _closeNoticeOpen = false;
                }
            }
        }
        base.OnFormClosing(e);
    }

    private const int WmQueryEndSession = 0x0011;

    /// <summary>
    /// Windows' shutdown and restart notification.
    ///
    /// This is the only chance the app gets to undo what it changed on the
    /// machine: after WM_QUERYENDSESSION the session manager waits a moment and
    /// then calls TerminateProcess, which runs no managed code — not
    /// ProcessExit, not any queued work. So the restore runs here, synchronously,
    /// and the message is passed on unchanged (returning 0 would hold up the
    /// shutdown).
    ///
    /// Failures are swallowed on purpose: refusing to let the user restart their
    /// machine over a proxy setting would be far worse than the setting.
    /// </summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmQueryEndSession)
        {
            Program.RestoreMachineForShutdown("WM_QUERYENDSESSION");
            m.Result = (IntPtr)1; // TRUE: this window is ready to close
            return;
        }
        base.WndProc(ref m);
    }

    /// <summary>True while Tor, the tunnel or the chain is up or changing state.</summary>
    private static bool EngineActive()
    {
        var s = AppState.State;
        if (s.Connecting || s.Stopping || s.TorRunning || s.Connected || s.Reconnecting)
            return true;
        return AppState.Chain.Status is ChainStatus.Connecting
            or ChainStatus.Connected
            or ChainStatus.Stopping;
    }

    private void ShowCloseBlockedNotice()
    {
        // This dialog is a notice too: marking it open keeps ShowNoticeIfAny
        // from stacking a queued startup/recovery notice on top of it while
        // the engine keeps posting state changes underneath.
        _noticeOpen = true;
        try
        {
            var notice = new Notice(
                -1, NoticeKind.CloseBlocked, "", CloseBlockedNoticeBlocks());
            new NoticeDialog(notice).ShowDialog(this);
        }
        finally
        {
            _noticeOpen = false;
            _closeNoticeOpen = false;
        }
    }

    private static IReadOnlyList<NoticeBlock> CloseBlockedNoticeBlocks() => NoticeLocalization.Pick(
        english: new NoticeBlock(
            Lead: "Stop DeltaTor before closing the window",
            Text: "DeltaTor is still running. Stop it in the main window first, " +
                "wait for it to shut down, then close the window."),
        russian: new NoticeBlock(
            Lead: "Остановите DeltaTor перед закрытием окна",
            Text: "DeltaTor всё ещё работает. Сначала остановите его в главном окне, " +
                "дождитесь завершения, затем закройте окно."),
        persian: new NoticeBlock(
            Lead: "قبل از بستن پنجره، دلتاتور را متوقف کنید",
            Text: "دلتاتور هنوز در حال اجراست. ابتدا آن را از پنجرهٔ اصلی متوقف کنید، " +
                "سپس پنجره را ببندید.",
            Rtl: true)
    );

    // ---- state plumbing -----------------------------------------------------

    private void OnStateChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(RefreshFromState);
            }
            catch (ObjectDisposedException)
            {
            }
            return;
        }
        RefreshFromState();
    }

    // Engine notifications arrive on engine threads; the tray is UI.
    private void OnEngineNotification(EngineNotification? n)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            if (InvokeRequired) BeginInvoke(() => _tray.SetNotification(n));
            else _tray.SetNotification(n);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
            // The handle went away between the check and the post.
        }
    }

    // A report arrives on whatever thread noticed the failure; the dialog is UI.
    private void OnErrorReport(ErrorReport report)
    {
        if (IsDisposed) return;
        if (!IsHandleCreated)
        {
            _pendingReport = report;
            return;
        }
        try
        {
            if (InvokeRequired) BeginInvoke(() => QueueReport(report));
            else QueueReport(report);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
            // The handle went away between the check and the post.
        }
    }

    private void QueueReport(ErrorReport report)
    {
        _pendingReport = report;
        ShowPendingReportIfAny();
    }

    /// <summary>
    /// Show a queued report once no other modal owns the message loop. Called
    /// from a state change too, so a report raised while a notice or the chain
    /// sheet was up is not lost: it opens when that modal closes.
    /// </summary>
    private void ShowPendingReportIfAny()
    {
        if (_reportOpen || _modalChildOpen || _noticeOpen) return;
        if (_pendingReport is not { } report) return;
        _pendingReport = null;
        _reportOpen = true;
        // Held like any other modal child: a notice queued underneath waits for
        // this dialog instead of opening a second modal loop.
        _modalChildOpen = true;
        try
        {
            using var dialog = new SendLogDialog(report);
            dialog.ShowDialog(this);
        }
        finally
        {
            _reportOpen = false;
            _modalChildOpen = false;
        }
        // A notice queued underneath was held by the modal latch; show it now
        // that the dialog is gone.
        RefreshFromState();
    }

    // The release check runs before the window is up: hold its toast for OnShown.
    private void OnReleaseNotice(ReleaseChecker.ReleaseNotice notice)
    {
        if (IsDisposed) return;
        if (!IsHandleCreated)
        {
            _pendingRelease = notice;
            return;
        }
        try
        {
            if (InvokeRequired) BeginInvoke(() => _tray.ShowRelease(notice));
            else _tray.ShowRelease(notice);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>System proxy mode is really up: Tor is at 100%, a live SOCKS
    /// endpoint exists, and the machine (not a tunnel) is doing the routing.
    /// The screen reads CONNECTED here — READY is reserved for the no-VPN
    /// (manual) mode, where the user points each app at the address.</summary>
    private static bool SysProxyLive(VpnState s) =>
        Config.SystemProxyMode && !Config.ProxyOnlyMode && s.SocksEndpoint.Length > 0;

    // ---- chain folding ------------------------------------------------------
    // While the chain is in flight the plain VPN state is empty on purpose —
    // its interface was torn down before the SSTP negotiation — so the ring,
    // the state word and the header fold the chain in, exactly as
    // MainScreen's `connecting`/`connected` do.

    private bool ChainConnecting => _chain.Status == ChainStatus.Connecting;
    private bool ChainConnected => _chain.Status == ChainStatus.Connected;
    private bool ChainFailed => _chain.Status == ChainStatus.Failed;
    private bool FoldedConnecting => _state.Connecting || ChainConnecting;
    private bool FoldedConnected => _state.Connected || ChainConnected;

    private void RefreshFromState()
    {
        _state = AppState.State;
        _chain = AppState.Chain;
        var now = Environment.TickCount64;

        var sc = UiHelpers.StateColor(_state, _chain);
        if (SysProxyLive(_state)) sc = DeltaTorTheme.Green;
        var sub = SubColor(_state);
        if (sc != _scTo || sub != _subTo)
        {
            _scFrom = _scCurrent;
            _scTo = sc;
            _subFrom = _subCurrent;
            _subTo = sub;
            _colorStart = now;
            _tweening = true;
        }

        // peakPct: reset on both edges of connecting, keep the high water
        // mark while a connect is running. Bootstrap percentages exist only
        // for Tor's own connect, so this reads the raw VPN flag.
        var connecting = _state.Connecting;
        if (connecting && !_wasConnecting) _peak = 0;
        if (!connecting) _peak = 0;
        if (connecting)
        {
            var max = 0;
            foreach (var v in _state.Transports.Values)
                if (v >= 0 && v > max) max = v;
            _peak = Math.Max(_peak, max);
        }
        _wasConnecting = connecting;

        // The pulse, rotation and breathe loops follow the folded flag: a
        // chain in flight owns the ring even while the VPN flag is empty.
        var folded = FoldedConnecting;
        if (folded && !_wasConnectingFolded)
        {
            _pulseStart = now;
            _rotStart = now;
            _breathStart = now;
        }
        _wasConnectingFolded = folded;

        // The glow means "working". A tunnel whose exit is not yet verified is
        // still working — the locator is out — so it pulses like a connect until
        // the country lands, then settles. The Windows-only system-proxy mode
        // keeps its halo while the endpoint is live.
        var glow = folded || (FoldedConnected && !_state.ExitConfirmed && !ChainConnected)
            || SysProxyLive(_state);
        if (glow && !_wasGlow) _ringPulseStart = now;
        _wasGlow = glow;

        _tick.Start();
        _drawer.NotifyStateChanged();
        _tray.UpdateMenu(_state);
        Invalidate();
        ShowNoticeIfAny();
        ShowPendingReportIfAny();
    }

    /// <summary>
    /// A notice is latched on its id and cleared by the UI itself, not by
    /// whatever the service does next: these describe an action the app took
    /// on the user's behalf, and the restart that action caused is exactly
    /// what would otherwise wipe them.
    /// </summary>
    private void ShowNoticeIfAny()
    {
        while (!_noticeOpen)
        {
            // A modal child (the chain sheet or a dialog) is up: hold the notice.
            // Showing it now would stack a second modal loop under the first and
            // can strand the dialog behind the other window, eating every click.
            if (_modalChildOpen) return;
            var notice = _state.Notice;
            if (notice is null) return;
            _noticeOpen = true;
            try
            {
                new NoticeDialog(notice).ShowDialog(this);
            }
            finally
            {
                _noticeOpen = false;
            }
            // The modal loop kept pumping events, so a notice may have been
            // cleared or replaced while the dialog was up.
            _state = AppState.State;
            // The intro stands between the card and its list: closing it
            // (button, Esc - all of them mean "understood") is what opens the
            // server sheet.
            if (notice.Kind == NoticeKind.ChainIntro) OpenChainSheet();
            // The first-run explainer leads into the proxy-mode explainer:
            // posting the next one here, after this dialog has closed, makes
            // them a sequence of dialogs instead of the later one replacing a
            // dialog before it is read. Re-read the state so the loop sees the
            // new notice.
            if (notice.Kind == NoticeKind.FirstRun)
            {
                Program.MaybeShowNextStartupNotice();
                _state = AppState.State;
            }
        }
    }

    private static Color SubColor(VpnState state)
    {
        if (state.Stopping || state.Reconnecting) return DeltaTorTheme.AmberLight;
        // Matches StateColor: green only once the exit is confirmed.
        if (state.Connected) return state.ExitConfirmed ? DeltaTorTheme.GreenLight : DeltaTorTheme.AmberLight;
        return DeltaTorTheme.Muted;
    }

    private void AnimationFrame()
    {
        // A modal child owns the message loop; the 16ms repaint loop would
        // only steal the cycles the modal needs to stay responsive.
        if (_modalChildOpen) return;

        var invalidate = false;

        if (_tweening)
        {
            var p = (Environment.TickCount64 - _colorStart) / 450.0;
            if (p >= 1.0)
            {
                p = 1.0;
                _tweening = false;
            }
            var t = Easing.FastOutSlowIn((float)p);
            _scCurrent = LerpColor(_scFrom, _scTo, t);
            _subCurrent = LerpColor(_subFrom, _subTo, t);
            invalidate = true;
        }

        if (FoldedConnecting)
            invalidate = true; // bg pulse, ring rotation and breathe
        else if (GlowLit)
            invalidate = true; // ring halo pulse stays lit while connected

        if (invalidate) Invalidate();
        else _tick.Stop();
    }

    private bool GlowLit => FoldedConnecting || FoldedConnected || SysProxyLive(_state);

    private static Color LerpColor(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t),
        (int)(a.G + (b.G - a.G) * t),
        (int)(a.B + (b.B - a.B) * t));

    /// <summary>Background pulse: 0.5→1 over <see cref="PulseDuration"/>, reversing.</summary>
    private float Pulse
    {
        get
        {
            if (!FoldedConnecting) return 0.5f;
            var phase = (Environment.TickCount64 - _pulseStart) % (PulseDuration * 2L);
            var p = phase < PulseDuration
                ? (float)phase / PulseDuration
                : 1f - (float)(phase - PulseDuration) / PulseDuration;
            return 0.5f + 0.5f * Easing.FastOutSlowIn(p);
        }
    }

    private float RingRotation =>
        FoldedConnecting
            ? (Environment.TickCount64 - _rotStart) % RotDuration * 360f / RotDuration
            : 0f;

    private float RingBreathe
    {
        get
        {
            if (!FoldedConnecting) return 1f;
            var phase = (Environment.TickCount64 - _breathStart) % (BreathDuration * 2L);
            var p = phase < BreathDuration
                ? (float)phase / BreathDuration
                : 1f - (float)(phase - BreathDuration) / BreathDuration;
            return 1f + 0.035f * Easing.FastOutSlowIn(p);
        }
    }

    private float RingPulse
    {
        get
        {
            if (!GlowLit) return 0.78f;
            var phase = (Environment.TickCount64 - _ringPulseStart) % (RingPulseDuration * 2L);
            var p = phase < RingPulseDuration
                ? (float)phase / RingPulseDuration
                : 1f - (float)(phase - RingPulseDuration) / RingPulseDuration;
            return 0.55f + 0.45f * Easing.FastOutSlowIn(p);
        }
    }

    // ---- input --------------------------------------------------------------

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;

        if (_menuRect.Contains(e.Location))
        {
            // The drawer is a child window, so opening it covers the pills
            // without this form having to hide anything.
            _drawer.Open();
            return;
        }

        if (_bannerRect.Width > 0 && _bannerRect.Contains(e.Location))
        {
            var rel = AppState.ReleaseState;
            if (rel.Newer && rel.LatestUrl.Length > 0)
                ReleaseChecker.OpenInBrowser(rel.LatestUrl);
            return;
        }

        if (_pillsEnabled && _pillActionRect.Width > 0 && _pillActionRect.Contains(e.Location))
        {
            PillActionClicked();
            return;
        }

        if (_pillsEnabled && _pillDisconnectRect.Width > 0 &&
            _pillDisconnectRect.Contains(e.Location))
        {
            Task.Run(BridgeRace.Disconnect);
            return;
        }

        if (_transportCardRect.Width > 0 && _transportCardRect.Contains(e.Location))
        {
            OpenTransportSheet();
            return;
        }

        if (_ringRect.Contains(e.Location))
        {
            PrimaryAction();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // The pills are painted, not child controls, so the hand cursor the
        // old GradientPill set for itself is restored here.
        var overPill = _pillsEnabled &&
            ((_pillActionRect.Width > 0 && _pillActionRect.Contains(e.Location)) ||
             (_pillDisconnectRect.Width > 0 && _pillDisconnectRect.Contains(e.Location)));
        var overTransport = _transportCardRect.Width > 0 &&
            _transportCardRect.Contains(e.Location);
        var want = (overPill || overTransport) ? Cursors.Hand : Cursors.Default;
        if (Cursor != want) Cursor = want;
    }

    /// <summary>MainScreen's action-pill onClick, the GradientPill.Clicked this
    /// replaced.</summary>
    private void PillActionClicked()
    {
        // System proxy mode is live: this pill is the machine-proxy switch —
        // ON points Windows at the bridge, OFF puts the old values back. The
        // tunnel path below does not apply here.
        if (_proxyLive && SysProxyLive(_state))
        {
            if (SystemProxy.IsApplied) SystemProxy.Clear();
            else SystemProxy.Apply("127.0.0.1", BridgeRace.ActiveHttpProxyPort);
            Invalidate();
            return;
        }
        // In no-VPN proxy mode the left pill shows the endpoint and does
        // nothing; pressing it would offer a start the engine declines.
        if (_proxyLive) return;
        StopOrStartVpn();
    }

    /// <summary>ProxyChainCard's onClick (MainActivity 1826): a live chain is
    /// ended by the card exactly as the ring would; an idle card raises the
    /// intro notice, which opens the sheet when dismissed.</summary>
    private void ChainCardTap()
    {
        if (ChainConnecting || ChainConnected)
        {
            PrimaryAction();
            return;
        }
        AppState.PostNoticeBlocks(NoticeKind.ChainIntro, "", ChainIntroNoticeBlocks());
    }

    /// <summary>chainIntroNoticeBlocks (MainActivity 324): what the chain is
    /// for, and what it costs, in the language picked at startup.</summary>
    private static IReadOnlyList<NoticeBlock> ChainIntroNoticeBlocks() => NoticeLocalization.Pick(
        english: new NoticeBlock(
            Lead: "Only for services like Gemini",
            Text: "This feature exists to reach services like Gemini that Tor cannot access. " +
                "It slows the connection down; use it only when you need it."),
        russian: new NoticeBlock(
            Lead: "Только для сервисов вроде Gemini",
            Text: "Эта функция нужна для доступа к сервисам вроде Gemini, которые через Tor " +
                "недоступны. Она замедляет соединение — пользуйтесь ею только когда нужно."),
        persian: new NoticeBlock(
            Lead: "فقط برای سرویسهایی مثل جمنای",
            Text: "این قابلیت فقط برای دسترسی به سرویسهایی مانند جمنای است که از طریق تور در دسترس نیستند. سرعت اتصال را کم میکند؛ فقط در صورت نیاز استفاده کنید.",
            Rtl: true)
    );

    /// <summary>MainScreen's onPrimary (MainActivity 162): each state gets
    /// the only action that actually does something.</summary>
    private void PrimaryAction()
    {
        var s = AppState.State;
        if (s.Stopping) return;
        // A chain in flight owns the ring: pressing it ends the chain, and the
        // plain Tor VPN it interrupted comes back by itself afterwards.
        if (ChainConnecting || ChainConnected)
        {
            Task.Run(BridgeRace.ChainDisconnect);
            return;
        }
        // A live SOCKS endpoint means proxy mode, where there is no VPN to
        // start. Must be checked before torRunning, which is also true in
        // this state and would otherwise send a start the engine declines.
        if (s.SocksEndpoint.Length > 0 || s.Connecting || s.Connected)
        {
            Task.Run(BridgeRace.Disconnect);
            return;
        }
        if (s.TorRunning)
        {
            Task.Run(ConnectCounter.CountConnect);
            Task.Run(BridgeRace.StartVpn);
            return;
        }
        Task.Run(ConnectCounter.CountConnect);
        Task.Run(BridgeRace.Connect);
    }

    /// <summary>The action pill: STOP VPN while a tunnel runs, otherwise the
    /// primary start path.</summary>
    private void StopOrStartVpn()
    {
        var s = AppState.State;
        if (s.Connected && !s.Stopping) Task.Run(BridgeRace.StopVpn);
        else PrimaryAction();
    }

    // ---- painting -----------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        PaintAirBackground(g);
        PaintHeader(g);
        PaintUpdateBanner(g);
        PaintStateBlock(g);
        PaintRing(g);
        PaintPrimaryLabel(g);
        PaintBottomPanel(g);
    }

    /// <summary>AirBackground (MainActivity 1204): base gradient, corner key
    /// light, state halo behind the ring, accent bloom at the bottom edge.</summary>
    private void PaintAirBackground(Graphics g)
    {
        var w = ClientSize.Width;
        var h = ClientSize.Height;
        var rect = new RectangleF(0, 0, w, h);

        // Base: #1B2030 → Bg → #0C0E15
        using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
            rect, Color.Transparent, Color.Transparent, 90f))
        {
            brush.InterpolationColors = new System.Drawing.Drawing2D.ColorBlend(3)
            {
                Positions = new[] { 0f, 0.5f, 1f },
                Colors = new[]
                {
                    Color.FromArgb(0xFF, 0x1B, 0x20, 0x30),
                    DeltaTorTheme.Bg,
                    Color.FromArgb(0xFF, 0x0C, 0x0E, 0x15)
                }
            };
            g.FillRectangle(brush, rect);
        }

        // Soft key light in the top-left corner.
        FillRadial(g, new PointF(w * 0.16f, h * 0.10f), w * 0.55f,
            Color.FromArgb(13, Color.White)); // white.copy(alpha = 0.05f)

        // State-colored halo exactly behind the ring; its alpha carries the
        // connect pulse (0.16 * pulse).
        var halo = (int)(255 * 0.16f * Pulse);
        FillRadial(g, new PointF(w / 2f, h / 2f), w * 0.58f,
            Color.FromArgb(halo, _scCurrent));

        // Faint accent bloom at the bottom edge.
        FillRadial(g, new PointF(w / 2f, h * 0.98f), w * 0.7f,
            Color.FromArgb(18, DeltaTorTheme.Accent)); // accent.copy(alpha = 0.07f)
    }

    private static void FillRadial(Graphics g, PointF center, float radius, Color inner)
    {
        using var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddEllipse(center.X - radius, center.Y - radius, radius * 2f, radius * 2f);
        using var brush = new System.Drawing.Drawing2D.PathGradientBrush(path)
        {
            CenterPoint = center,
            CenterColor = inner,
            SurroundColors = new[] { Color.Transparent }
        };
        g.FillEllipse(brush, center.X - radius, center.Y - radius, radius * 2f, radius * 2f);
    }

    /// <summary>Header (MainActivity 1264): drawer button, DELTA·TOR wordmark,
    /// status chip, and the transparent→Border→transparent rule under them.</summary>
    private void PaintHeader(Graphics g)
    {
        const float padX = 16f;
        const float padY = 14f;
        const float box = 34f;

        // Drawer button (MainActivity Header): a 34dp Surface tile with an
        // 11dp radius and a 1dp BorderLight hairline, the 15dp menu glyph
        // centred inside it.
        var menu = new RectangleF(padX, padY, box, box);
        _menuRect = menu;
        using (var path = DrawUtil.RoundedRect(menu, 11f))
        {
            using var fill = new SolidBrush(DeltaTorTheme.Surface);
            g.FillPath(fill, path);
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }
        var glyph = new RectangleF(
            menu.X + (box - 15f) / 2f, menu.Y + (box - 15f) / 2f, 15f, 15f);
        Icons.Menu(g, glyph, DeltaTorTheme.AccentLight);

        // Wordmark: "DELTA" in Text + "TOR" in AccentLight, letterSpacing 2.6.
        using var wmFont = new Font(DeltaTorTheme.FontFamilyName, 10.5f, FontStyle.Bold);
        var lineH = g.MeasureString("A", wmFont).Height;
        var wmY = menu.Y + (box - lineH) / 2f;
        var x = menu.Right + 11f;
        using (var brush = new SolidBrush(DeltaTorTheme.Text))
        {
            DrawUtil.DrawSpaced(g, "DELTA", wmFont, brush, x, wmY, 200f, 2.6f);
            x += DrawUtil.SpacedWidth("DELTA", wmFont, 2.6f) + 2.6f;
        }
        using (var brush = new SolidBrush(DeltaTorTheme.AccentLight))
            DrawUtil.DrawSpaced(g, "TOR", wmFont, brush, x, wmY, 200f, 2.6f);

        // Status chip, right-aligned on the menu row: Surface pill, BorderLight
        // hairline, 9px state dot, labelSmall bold in the state color.
        var label = SysProxyLive(_state)
            ? "CONNECTED"
            : UiHelpers.StatusLabel(_state, _chain);
        using var capFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
        var textH = g.MeasureString(label, capFont).Height;
        var textW = DrawUtil.SpacedWidth(label, capFont, 1.1f);
        var chipH = Math.Max(9f, textH) + 12f;
        var chipW = 12f + 9f + 8f + textW + 12f;
        var chip = new RectangleF(
            ClientSize.Width - padX - chipW, menu.Y + (box - chipH) / 2f, chipW, chipH);
        using (var path = DrawUtil.RoundedRect(chip, chipH / 2f))
        {
            using var fill = new SolidBrush(DeltaTorTheme.Surface);
            g.FillPath(fill, path);
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }
        using (var dot = new SolidBrush(_scCurrent))
            g.FillEllipse(dot, chip.X + 12f, chip.Y + (chipH - 9f) / 2f, 9f, 9f);
        using (var brush = new SolidBrush(_scCurrent))
            DrawUtil.DrawSpaced(g, label, capFont, brush,
                chip.X + 12f + 9f + 8f, chip.Y + (chipH - textH) / 2f, textW + 2f, 1.1f);

        // Rule: transparent → Border → transparent, 14 below the row.
        var ruleY = menu.Bottom + 14f;
        using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
            new RectangleF(padX, ruleY, ClientSize.Width - padX * 2f, 1f),
            Color.Transparent, Color.Transparent, 0f))
        {
            brush.InterpolationColors = new System.Drawing.Drawing2D.ColorBlend(3)
            {
                Positions = new[] { 0f, 0.5f, 1f },
                Colors = new[] { Color.Transparent, DeltaTorTheme.Border, Color.Transparent }
            };
            g.FillRectangle(brush, padX, ruleY, ClientSize.Width - padX * 2f, 1f);
        }
    }

    /// <summary>UpdateBanner (MainActivity 2647): sits 98px from the top while
    /// a newer release exists, and opens the release page on click.</summary>
    private void PaintUpdateBanner(Graphics g)
    {
        _bannerRect = RectangleF.Empty;
        var rel = AppState.ReleaseState;
        if (!rel.Newer || rel.LatestVersion.Length == 0) return;

        const float x = 20f;
        const float y = 98f;
        var w = ClientSize.Width - x * 2f;

        using var titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
        // bodySmall (12sp) → the Small step of the ladder.
        using var bodyFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt, FontStyle.Regular);
        var rowH = Math.Max(9f, g.MeasureString("A", titleFont).Height);
        var subH = g.MeasureString("A", bodyFont).Height;
        var h = 12f + rowH + 5f + subH + 12f;

        var rect = new RectangleF(x, y, w, h);
        _bannerRect = rect;
        using (var path = DrawUtil.RoundedRect(rect, 16f))
        {
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                rect, Color.FromArgb(0xFF, 0x2A, 0x21, 0x40), DeltaTorTheme.Surface, 0f))
                g.FillPath(brush, path);
            using var pen = new Pen(Color.FromArgb(115, DeltaTorTheme.Accent)); // accent 0.45
            g.DrawPath(pen, path);
        }

        using (var dot = new SolidBrush(DeltaTorTheme.Amber))
            g.FillEllipse(dot, x + 14f, y + 12f + (rowH - 9f) / 2f, 9f, 9f);
        using (var brush = new SolidBrush(DeltaTorTheme.GreenLight))
            DrawUtil.DrawSpaced(g, $"NEW RELEASE v{rel.LatestVersion}", titleFont, brush,
                x + 14f + 9f + 8f, y + 12f, w - 14f * 2f - 17f, 1.3f);
        using (var brush = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g,
                "Update available \u00b7 tap to open the release page",
                bodyFont, brush, x + 14f, y + 12f + rowH + 5f,
                w - 14f * 2f, 0.2f);
    }

    /// <summary>StateBlock (MainActivity 1355): the big state word with its
    /// soft shadow and the animated subline under it, centered 112 above the
    /// window center.</summary>
    private void PaintStateBlock(Graphics g)
    {
        var s = _state;
        var hasError = s.Error != null || ChainFailed;
        var sysLive = SysProxyLive(s);
        var word = sysLive
            ? "CONNECTED"
            : UiHelpers.WordFor(
                FoldedConnecting, s.TorRunning, FoldedConnected, s.Reconnecting, s.Stopping,
                hasError, s.ExitConfirmed || ChainConnected);
        var sub = sysLive
            ? "SYSTEM PROXY ACTIVE"
            : UiHelpers.SublineFor(
                FoldedConnecting, s.TorRunning, FoldedConnected, s.Reconnecting, s.Stopping,
                s.Transport, _peak, hasError, s.ExitConfirmed || ChainConnected);

        using var wordFont = new Font(DeltaTorTheme.FontFamilyName, 20f, FontStyle.Bold);
        using var subFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);

        var wordH = g.MeasureString(word, wordFont).Height;
        var subH = sub.Length > 0 ? g.MeasureString(sub, subFont).Height : 0f;
        var blockH = wordH + 8f + subH;
        var cy = ClientSize.Height / 2f;
        // Android: StateBlock is align(Center).offset(y = (-112).dp).
        var top = cy - 112f - blockH / 2f;

        DrawSpacedShadow(g, word, wordFont, _scCurrent, ClientSize.Width, top,
            Color.FromArgb(115, Color.Black)); // black 0.45, offset (0, 4)
        if (sub.Length > 0)
        {
            using var brush = new SolidBrush(_subCurrent);
            DrawUtil.DrawSpacedCentered(g, sub, subFont, brush,
                new RectangleF(32f, top + wordH + 8f, ClientSize.Width - 64f, subH), 1.4f);
        }
    }

    /// <summary>Centered letter-spaced text with the big word's soft shadow
    /// (Compose Shadow(black 0.45, offset (0,4), blur 10) approximated by a
    /// jittered low-alpha pass under the glyphs). Centering uses the client
    /// width, never g.ClipBounds: a partial repaint (the strips a closing
    /// drawer or a dialog uncovers) has a narrow clip, and centering on that
    /// clip would draw the word shifted in each strip.</summary>
    private static void DrawSpacedShadow(
        Graphics g, string text, Font font, Color color, float clientW, float top,
        Color shadow)
    {
        var w = DrawUtil.SpacedWidth(text, font, 2.5f);
        var x0 = (clientW - w) / 2f;
        var y = top;

        using var shadowBrush = new SolidBrush(shadow);
        using var mainBrush = new SolidBrush(color);
        // Shadow pass: a small jittered ring under and slightly right of the
        // glyphs, standing in for the blur radius.
        for (var i = 0; i < 8; i++)
        {
            var a = i * Math.PI / 4.0;
            var dx = (float)Math.Cos(a) * 4f;
            var dy = 4f + (float)Math.Sin(a) * 4f;
            DrawUtil.DrawSpaced(g, text, font, shadowBrush, x0 + dx, y + dy,
                float.MaxValue, 2.5f);
        }
        DrawUtil.DrawSpaced(g, text, font, mainBrush, x0, y, float.MaxValue, 2.5f);
    }

    /// <summary>RingButton (MainActivity 1415): halo, rotating beam, track,
    /// progress arc, matte disc and the power glyph — always dead-center,
    /// scaled by the breathing loop while connecting.</summary>
    private void PaintRing(Graphics g)
    {
        var cx = ClientSize.Width / 2f;
        var cy = ClientSize.Height / 2f;
        _ringRect = new RectangleF(cx - 76f, cy - 76f, 152f, 152f);

        var connecting = FoldedConnecting;
        var glow = GlowLit ? _scCurrent : (Color?)null;
        var scale = connecting ? RingBreathe : 1f;

        // Ambient halo (pulse while lit), radius 130.
        var haloR = 130f * scale;
        if (glow.HasValue)
        {
            var alpha = (int)(255 * 0.30f * RingPulse);
            FillRadial(g, new PointF(cx, cy), haloR, Color.FromArgb(alpha, glow.Value));
        }
        else
        {
            FillRadial(g, new PointF(cx, cy), haloR,
                Color.FromArgb(26, DeltaTorTheme.BorderLight)); // borderLight 0.10
        }

        var r = 76f * scale;

        // Rotating beam trail behind the track while connecting: a sweep
        // gradient [0, 0.30, 0], drawn as fading arc slices.
        if (connecting)
        {
            var rot = RingRotation;
            const int slices = 60;
            for (var i = 0; i < slices; i++)
            {
                var pos = (i + 0.5f) / slices;
                var a = pos < 0.5f
                    ? 0.30f * pos / 0.5f
                    : 0.30f * (1f - (pos - 0.5f) / 0.5f);
                using var pen = new Pen(Color.FromArgb((int)(255 * a), _scCurrent), 10f)
                {
                    StartCap = System.Drawing.Drawing2D.LineCap.Round,
                    EndCap = System.Drawing.Drawing2D.LineCap.Round
                };
                g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f,
                    rot + i * (360f / slices), 360f / slices + 1f);
            }
        }

        // Thin flat track ring.
        using (var pen = new Pen(Color.FromArgb(89, DeltaTorTheme.BorderLight), 2f)) // 0.35
        {
            pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, -90f, 360f);
        }

        // Progress arc: one solid state color, always from the top.
        var prog = Math.Clamp(RingProgress(), 0f, 1f);
        if (prog > 0f)
        {
            using var pen = new Pen(_scCurrent, 6f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round
            };
            g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, -90f, 360f * prog);
        }

        // Flat matte disc: Surface → #0F1119, hairlined in Border.
        var inner = r - 9f * scale;
        using (var disc = new System.Drawing.Drawing2D.GraphicsPath())
        {
            disc.AddEllipse(cx - inner, cy - inner, inner * 2f, inner * 2f);
            using var brush = new System.Drawing.Drawing2D.PathGradientBrush(disc)
            {
                CenterPoint = new PointF(cx, cy),
                CenterColor = DeltaTorTheme.Surface,
                SurroundColors = new[] { Color.FromArgb(0xFF, 0x0F, 0x11, 0x19) }
            };
            g.FillEllipse(brush, cx - inner, cy - inner, inner * 2f, inner * 2f);
        }
        using (var pen = new Pen(Color.FromArgb(230, DeltaTorTheme.Border))) // Border 0.9
            g.DrawEllipse(pen, cx - inner, cy - inner, inner * 2f, inner * 2f);

        // The power glyph — crisp single color: 280° arc from 310° plus the stem.
        var rg = inner * 0.46f;
        var gp = 9f;
        // The Windows-only system-proxy mode counts as connected for the glyph;
        // a tunnel whose exit test has not answered yet still reads as connecting.
        var glyphColor = UiHelpers.GlyphColor(
            connecting || (FoldedConnected && !_state.ExitConfirmed && !ChainConnected),
            (FoldedConnected && (_state.ExitConfirmed || ChainConnected)) || SysProxyLive(_state),
            _state.Stopping);
        using (var pen = new Pen(glyphColor, gp)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round
        })
        {
            g.DrawArc(pen, cx - rg, cy - rg, rg * 2f, rg * 2f, 310f, 280f);
            g.DrawLine(pen, cx, cy - rg, cx, cy + rg * 0.5f);
        }
    }

    /// <summary>ringProgressOf (MainActivity 1196): bootstrap progress only
    /// while connecting and Tor is not up yet.</summary>
    private float RingProgress()
    {
        var s = _state;
        return s.Connecting && !s.TorRunning && _peak > 0 ? _peak / 100f : 0f;
    }

    /// <summary>The action word under the ring (MainActivity 420): CANCEL /
    /// DISCONNECT / START VPN / CONNECT, or the error itself in red.</summary>
    private void PaintPrimaryLabel(Graphics g)
    {
        var text = UiHelpers.LabelText(_state, _chain);
        if (text.Length == 0) return;

        // Android: bodyLarge (14sp) with letterSpacing 1.4 — the Body step of
        // the ladder, the same size the action pills use.
        using var font = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular);
        var lineH = g.MeasureString(text, font).Height;
        var cy = ClientSize.Height / 2f + 106f;
        var color = _state.Error != null ? DeltaTorTheme.Red : DeltaTorTheme.Muted;
        using var brush = new SolidBrush(color);
        DrawUtil.DrawSpacedCentered(g, text, font, brush,
            new RectangleF(32f, cy - lineH / 2f, ClientSize.Width - 64f, lineH), 1.4f);
    }

    /// <summary>BottomPanel (MainActivity 2608): action pills (kept in place
    /// during teardown, just relabeling and dimming), the two stat cards,
    /// the two info pills and the transport card, bottom-centered. The panel
    /// obeys Android's one law — never more than a third of the screen, and
    /// scrollable when a short window leaves the stack less room than it
    /// needs.</summary>
    private void PaintBottomPanel(Graphics g)
    {
        var s = _state;
        const float padX = 20f;
        var rowW = ClientSize.Width - padX * 2f;
        var halfW = (rowW - 10f) / 2f;
        var statW = (rowW - 8f) / 2f;

        using var capBold = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
        // StatCard's value is titleLarge (17sp) → Title; InfoPill's value is
        // bodyMedium (14sp) → Body.
        using var statValueBold = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.TitlePt, FontStyle.Bold);
        using var infoValueBold = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
        var labelLine = g.MeasureString("A", capBold).Height;
        var statValueLine = g.MeasureString("A", statValueBold).Height;
        var infoValueLine = g.MeasureString("A", infoValueBold).Height;

        // Windows-only tweak: the bottom boxes are two thirds of their
        // Android-parity height, with their inner stacks tightened to match.
        const float BoxScale = 2f / 3f;
        // InfoPill: 7dp padding, label, 3dp, value, 7dp (MainActivity 3224).
        var infoH = (7f + labelLine + 3f + infoValueLine + 7f) * BoxScale;
        // StatCard: 8dp padding, the 15dp arrow row, 4dp, value, 8dp.
        var statH = (8f + Math.Max(15f, labelLine) + 4f + statValueLine + 8f) * BoxScale;
        // Android's transport button is a fixed 40dp row (MainActivity 2771).
        var transportH = 40f * BoxScale;
        var pillH = 40f * BoxScale;
        var busy = s.Connecting || s.Stopping;
        _proxyLive = s.SocksEndpoint.Length > 0;

        // The chain card lives in the left drawer now; the panel below the
        // ring keeps only the action pills and the live statistics.
        // The action row is never removed. During teardown the left pill keeps
        // its slot and just relabels to START VPN, dimmed until the cores are
        // gone: a start click there would race the teardown for the ports, but
        // hiding the row made both buttons blink out and back in on every stop.
        // In proxy mode it becomes the endpoint pill instead of a lying
        // START VPN the engine would decline.
        var pillsVisible = s.Connected || s.TorRunning || s.Stopping;
        // GradientPill's default height is 40dp (scaled like the boxes), and
        // Android puts an 8dp spacer under the row.
        var pillsH = pillsVisible ? pillH + 8f : 0f;
        // Panel stack, top to bottom: action pills, the two stat cards (one
        // row), the two info pills and the transport card, with Android's
        // 4 / 8 / 9 / 12 dp around and between them.
        const float transportBottomGap = 12f;
        var contentH = 4f + pillsH + statH + 8f + infoH + 9f + transportH + transportBottomGap;

        // Android: heightIn(max = screenHeightDp / 3) with verticalScroll.
        // The stack can never grow up into the ring; when a short window
        // leaves less than a third for it, the top scrolls away instead.
        var capH = ClientSize.Height / 3f;
        _panelOverflow = Math.Max(0f, contentH - capH);
        if (_panelScroll > _panelOverflow) _panelScroll = _panelOverflow;
        if (_panelScroll < 0f) _panelScroll = 0f;
        var shift = _panelOverflow - _panelScroll;
        _panelTop = ClientSize.Height - capH;
        var clipState = g.Save();
        if (_panelOverflow > 0f)
            g.SetClip(new RectangleF(0f, _panelTop, ClientSize.Width, capH),
                System.Drawing.Drawing2D.CombineMode.Intersect);

        var y = ClientSize.Height - contentH + shift;

        _pillActionRect = RectangleF.Empty;
        _pillDisconnectRect = RectangleF.Empty;
        _transportCardRect = RectangleF.Empty;
        _pillsEnabled = !busy;
        if (pillsVisible)
        {
            // Live endpoint: system-proxy mode turns this pill into the
            // machine-proxy switch (no address dump); no-VPN mode keeps
            // showing where to point the apps.
            var actionLabel = _proxyLive
                ? SysProxyLive(s)
                    ? (SystemProxy.IsApplied ? "SYSTEM PROXY ON" : "SYSTEM PROXY OFF")
                    : "SOCKS5 " + StripScheme(s.SocksEndpoint)
                : s.Connected && !s.Stopping
                    ? "STOP VPN"
                    : "START VPN";
            // Draw the full pills (the clip above trims a scrolled-away part)
            // and keep only the visible intersection for the hit test, so a
            // half-scrolled pill cannot be clipped into a shorter shape.
            var actionPill = new RectangleF(padX, y, halfW, pillH);
            var disconnectPill = new RectangleF(padX + halfW + 10f, y, halfW, pillH);
            _pillActionRect = VisiblePart(actionPill);
            _pillDisconnectRect = VisiblePart(disconnectPill);
            DrawPill(g, actionPill, actionLabel, !busy);
            DrawPill(g, disconnectPill, "DISCONNECT", !busy);
            y += pillH + 8f;
        }

        // Speed: live on the home screen itself, not only in a notification.
        // Android shows one combined figure per card (rx + tx), so this does
        // too. The proxy modes count bytes through Tor's own accounting, so
        // they are just as live as a tunnel connection — the gate is "a live
        // data path exists", not "a TUN adapter exists".
        var live = s.Connected || _proxyLive;
        var speed = live
            ? UiHelpers.FormatBytes((long)(s.RxSpeed + s.TxSpeed)) + "/s"
            : "--";
        var total = UiHelpers.FormatBytes(s.RxBytes + s.TxBytes);
        DrawStatCard(g, padX, y, statW, statH, "SPEED",
            speed, capBold, statValueBold, DeltaTorTheme.Accent);
        DrawStatCard(g, padX + statW + 8f, y, statW, statH, "TOTAL",
            total, capBold, statValueBold, DeltaTorTheme.Green);
        y += statH + 8f;

        var uptime = live
            ? UiHelpers.FormatDuration(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - s.ConnectedAtMillis)
            : "--";
        var exit = s.ExitCode.Length > 0
            ? $"{UiHelpers.FlagEmoji(s.ExitCode)} {s.ExitName}".Trim()
            : live
                ? "Locating …"
                : "--";
        DrawInfoPill(g, padX, y, statW, infoH, "UP TIME", uptime, capBold, infoValueBold);
        DrawInfoPill(g, padX + statW + 8f, y, statW, infoH, "EXIT", exit, capBold, infoValueBold);
        y += infoH + 9f;

        // Transport card (StatCard style): placed last so it sits at the very
        // bottom of the panel, below the info pills (MainActivity 2718).
        var transportCard = new RectangleF(padX, y, rowW, transportH);
        _transportCardRect = VisiblePart(transportCard);
        DrawTransportCard(g, transportCard, Config.TransportMode, capBold);

        g.Restore(clipState);
    }

    /// <summary>Intersect a panel rect with the visible third of the window,
    /// so a row scrolled out of view cannot be clicked through the ring.</summary>
    private RectangleF VisiblePart(RectangleF rect)
    {
        if (_panelOverflow <= 0f) return rect;
        var clipped = RectangleF.Intersect(rect,
            new RectangleF(0f, _panelTop, ClientSize.Width, ClientSize.Height - _panelTop));
        return clipped.Width > 0f && clipped.Height > 0f ? clipped : RectangleF.Empty;
    }

    /// <summary>Android's verticalScroll on the panel: one wheel notch moves
    /// a row, clamped to the overflow the third-of-screen cap leaves over.</summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_panelOverflow <= 0f) return;
        _panelScroll -= Math.Sign(e.Delta) * 40f;
        if (_panelScroll < 0f) _panelScroll = 0f;
        if (_panelScroll > _panelOverflow) _panelScroll = _panelOverflow;
        Invalidate();
    }

    /// <summary>
    /// Raise the server sheet (MainScreen's showChainSheet): a modal child, so
    /// the modal-child latch keeps the notice queue and the animation loop calm
    /// while it is up. A pick either dials the chain, or, in no-VPN proxy mode,
    /// asks first - switching modes is the user's call, not the app's.
    /// </summary>
    private void OpenChainSheet()
    {
        if (_modalChildOpen) return;
        _modalChildOpen = true;
        try
        {
            using var sheet = new ChainSheet();
            if (sheet.ShowDialog(this) == DialogResult.OK && sheet.PickedHost.Length > 0)
            {
                var host = sheet.PickedHost;
                var port = sheet.PickedPort;
                if (Config.ProxyOnlyMode)
                {
                    // Proxy mode holds no VPN interface, and the chain is a
                    // VPN. Rather than running one underneath the other and
                    // calling that a chain, ask.
                    using var warn = new ChainWarningDialog();
                    if (warn.ShowDialog(this) == DialogResult.OK)
                    {
                        Config.ProxyOnlyMode = false;
                        Task.Run(ConnectCounter.CountConnect);
                        Task.Run(() => BridgeRace.ChainConnect(host, port));
                    }
                }
                else
                {
                    Task.Run(ConnectCounter.CountConnect);
                    Task.Run(() => BridgeRace.ChainConnect(host, port));
                }
            }
        }
        finally
        {
            _modalChildOpen = false;
            RefreshFromState();
        }
    }

    /// <summary>Open the transport mode sheet (matching Android's TransportSheet).
    /// Uses the same Drop infrastructure as the drawer dropdowns.</summary>
    private void OpenTransportSheet()
    {
        if (_modalChildOpen) return;
        _modalChildOpen = true;
        try
        {
            using var sheet = new TransportSheet { CurrentMode = Config.TransportMode };
            if (sheet.ShowDialog(this) == DialogResult.OK && sheet.PickedMode.Length > 0)
            {
                Config.TransportMode = sheet.PickedMode;
                AppState.SetMode(sheet.PickedMode);
                RefreshFromState();
            }
        }
        finally
        {
            _modalChildOpen = false;
        }
    }

    /// <summary>Kotlin substringAfter("://"): the endpoint without its scheme.</summary>
    private static string StripScheme(string endpoint)
    {
        var idx = endpoint.IndexOf("://", StringComparison.Ordinal);
        return idx >= 0 ? endpoint[(idx + 2)..] : endpoint;
    }

    /// <summary>StatCard (MainActivity 3185): the two 15dp arrow glyphs and the
    /// label on one row, then one big value, on a SurfaceAlt→Surface tile with
    /// a 14dp radius and a Border hairline.</summary>
    private void DrawStatCard(
        Graphics g, float x, float y, float w, float h,
        string label, string value, Font capFont, Font valueFont, Color accent)
    {
        var rect = new RectangleF(x, y, w, h);
        using (var path = DrawUtil.RoundedRect(rect, 14f))
        {
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                rect, DeltaTorTheme.SurfaceAlt, DeltaTorTheme.Surface, 90f))
                g.FillPath(brush, path);
            using var pen = new Pen(DeltaTorTheme.Border);
            g.DrawPath(pen, path);
        }

        var labelLine = g.MeasureString("A", capFont).Height;
        var valueLine = g.MeasureString("A", valueFont).Height;
        // The card is two thirds of Android's height, so the stack is
        // vertically centred in it with a 1px gap between the two lines and
        // the arrows shrunk to match the reduced row.
        const float lineGap = 1f;
        var rowH = labelLine;
        var padY = (h - rowH - lineGap - valueLine) / 2f;
        var rowY = y + padY;
        var arrow = Math.Min(15f, Math.Max(8f, rowH * 0.75f));

        // Android: ArrowIcon up, ArrowIcon down — no gap between them — then
        // a 7dp spacer before the label.
        Icons.Arrow(g, new RectangleF(x + 12f, rowY + (rowH - arrow) / 2f, arrow, arrow),
            accent, true);
        Icons.Arrow(g, new RectangleF(x + 12f + arrow, rowY + (rowH - arrow) / 2f, arrow, arrow),
            accent, false);

        var labelX = x + 12f + arrow * 2f + 7f;
        using (var brush = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g, label, capFont, brush,
                labelX, rowY, x + w - 12f - labelX, 1.2f);
        using (var brush = new SolidBrush(DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, value, valueFont, brush,
                x + 12f, rowY + rowH + lineGap, w - 24f, 0.4f);
    }

    /// <summary>Transport card (MainActivity 2739): StatCard style with coloured
    /// dot, label "Transport: WebTunnel ▼", SurfaceAlt→Surface gradient, Border hairline.
    /// Clicking opens the transport dropdown (reusing the Drawer's list).</summary>
    private void DrawTransportCard(Graphics g, RectangleF rect, string transportMode, Font labelFont)
    {
        using (var path = DrawUtil.RoundedRect(rect, 14f))
        {
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                rect, DeltaTorTheme.SurfaceAlt, DeltaTorTheme.Surface, 90f))
                g.FillPath(brush, path);
            using var pen = new Pen(DeltaTorTheme.Border);
            g.DrawPath(pen, path);
        }

        // Android's label is labelSmall (10sp) → the Caption step.
        var labelLine = g.MeasureString("A", labelFont).Height;

        // Label: "Transport: WebTunnel ▼"
        // The whole row (dot + gap + label) is centred in the card, as Android's
        // Box(contentAlignment = Center) does it.
        var displayName = GetTransportDisplayName(transportMode);
        const float dotSize = 7f;
        const float dotGap = 7f;
        const float spacing = 1.2f;
        // The row keeps the card's own side padding, so a long transport name
        // is ellipsized instead of running past the card's edge.
        var labelMaxW = rect.Width - 24f - dotSize - dotGap;
        var label = DrawUtil.Ellipsize(
            $"Transport: {displayName} ▼", labelFont, spacing, labelMaxW);
        // The drawn width is the GDI advance plus the letter spacing, so it is
        // SpacedWidth and not MeasureString (which returns ink plus padding).
        var labelW = DrawUtil.SpacedWidth(label, labelFont, spacing);
        var rowW = dotSize + dotGap + labelW;
        var rowX = rect.X + (rect.Width - rowW) / 2f;

        // Coloured dot (7dp in Android)
        var dotColor = GetTransportDotColor(transportMode);
        var dotX = rowX;
        var dotY = rect.Y + (rect.Height - dotSize) / 2f;
        using (var dotPath = DrawUtil.RoundedRect(new RectangleF(dotX, dotY, dotSize, dotSize), 3.5f))
        using (var dotBrush = new SolidBrush(dotColor))
            g.FillPath(dotBrush, dotPath);

        var labelX = dotX + dotSize + dotGap;
        using (var brush = new SolidBrush(DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, label, labelFont, brush,
                labelX, rect.Y + (rect.Height - labelLine) / 2f, labelMaxW, spacing);
    }

    private static string GetTransportDisplayName(string mode) => mode switch
    {
        ParallelTorManager.TransportAuto => "Auto",
        ParallelTorManager.TransportCombined => "Combined",
        ParallelTorManager.TransportFresh => "Fresh",
        ParallelTorManager.TransportVanilla => "Vanilla",
        ParallelTorManager.TransportObfs4 => "obfs4",
        ParallelTorManager.TransportWebtunnel => "WebTunnel",
        ParallelTorManager.TransportSnowflake => "Snowflake",
        ParallelTorManager.TransportMeekLite => "Meek Lite",
        ParallelTorManager.TransportDnstt => "dnstt",
        ParallelTorManager.TransportDirect => "Direct",
        ParallelTorManager.TransportCustom => "Custom",
        _ => mode
    };

    private static Color GetTransportDotColor(string mode) => mode switch
    {
        ParallelTorManager.TransportAuto => DeltaTorTheme.Accent,
        ParallelTorManager.TransportCombined => DeltaTorTheme.Amber,
        ParallelTorManager.TransportFresh => DeltaTorTheme.Green,
        ParallelTorManager.TransportVanilla => DeltaTorTheme.Accent,
        ParallelTorManager.TransportObfs4 => DeltaTorTheme.Green,
        ParallelTorManager.TransportWebtunnel => DeltaTorTheme.Amber,
        ParallelTorManager.TransportSnowflake => DeltaTorTheme.AccentSoft,
        ParallelTorManager.TransportMeekLite => DeltaTorTheme.Amber,
        ParallelTorManager.TransportDnstt => DeltaTorTheme.Green,
        ParallelTorManager.TransportDirect => DeltaTorTheme.Muted,
        ParallelTorManager.TransportCustom => DeltaTorTheme.Red,
        _ => DeltaTorTheme.Accent
    };

    /// <summary>InfoPill (MainActivity 3224): label over value on a Surface
    /// tile with a 12dp radius, a BorderLight hairline and 12×7dp padding.</summary>
    private void DrawInfoPill(
        Graphics g, float x, float y, float w, float h,
        string label, string value, Font capFont, Font valueFont)
    {
        var rect = new RectangleF(x, y, w, h);
        using (var path = DrawUtil.RoundedRect(rect, 12f))
        {
            using var fill = new SolidBrush(DeltaTorTheme.Surface);
            g.FillPath(fill, path);
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }

        var labelLine = g.MeasureString(label, capFont).Height;
        var valueLine = g.MeasureString("A", valueFont).Height;
        // The pill is two thirds of Android's height: the label and value stay
        // stacked, with whatever room is left split into a small gap and a
        // centred top/bottom padding.
        var stackGap = Math.Max(0f, Math.Min(3f, h - labelLine - valueLine));
        var padY = (h - labelLine - valueLine - stackGap) / 2f;
        using (var brush = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g, label, capFont, brush, x + 12f, y + padY, w - 24f, 1.2f);

        // The value may lead with a flag emoji (EXIT): draw it as an image
        // (emoji render as "DE" without the emoji font) and shift the text,
        // keeping the emoji only when no image ships for the code.
        var valueY = y + padY + labelLine + stackGap;
        var valueX = x + 12f;
        var valueText = value;
        var probe = value;
        if (UiHelpers.TrySplitFlag(ref probe, out var flagCode))
        {
            var drew = flagCode == "--";
            if (drew)
                Icons.Globe(g, new RectangleF(valueX + 1f,
                    valueY + (valueLine - 13f) / 2f, 13f, 13f), DeltaTorTheme.Text);
            else
                drew = UiHelpers.DrawFlag(g, flagCode, valueX,
                    valueY + (valueLine - 12f) / 2f, 16f);
            if (drew)
            {
                valueText = probe;
                valueX += 16f + 6f;
            }
        }
        using (var brush = new SolidBrush(DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, valueText, valueFont, brush,
                valueX, valueY, x + w - 12f - valueX, 0f);
    }

    /// <summary>BottomPanel's action pill, painted by this form (the Android
    /// GradientPill look: 40dp tall, fully rounded, Surface→SurfaceAlt
    /// horizontal gradient, 1dp BorderLight hairline, bold letter-spaced
    /// label). It is painted here instead of living as a child GradientPill so
    /// the drawer — itself a child window — always covers it, and so it can
    /// never be left at a never-painted (black) child buffer when it first
    /// becomes visible while this form's own paint is clipped by the drawer.</summary>
    private static void DrawPill(Graphics g, RectangleF rect, string label, bool enabled)
    {
        // Half-height radius makes the ends fully round; the 0.5px inset keeps
        // the anti-aliased fill inside the layout rect instead of straddling
        // its edge.
        var box = new RectangleF(rect.X + 0.5f, rect.Y + 0.5f,
            rect.Width - 1f, rect.Height - 1f);
        using (var path = DrawUtil.RoundedRect(box, rect.Height / 2f))
        {
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                box, DeltaTorTheme.Surface, DeltaTorTheme.SurfaceAlt, 0f))
                g.FillPath(brush, path);
            // GradientPill draws its border whatever the fill is: unfilled
            // pills hairline in BorderLight.
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }

        // A dimmed label (Text 40%) is the only cue while inert, so the pill
        // keeps its size instead of blinking out of the row during a teardown.
        var color = enabled ? DeltaTorTheme.Text : Color.FromArgb(102, DeltaTorTheme.Text);
        using var font = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
        // GradientPill pins 1.2sp tracking whatever the pill height.
        const float spacing = 1.2f;
        var inner = new RectangleF(rect.X + 6f, rect.Y, rect.Width - 12f, rect.Height);
        using var textBrush = new SolidBrush(color);
        DrawUtil.DrawSpacedCentered(g, label, font, textBrush, inner, spacing);
    }
}
