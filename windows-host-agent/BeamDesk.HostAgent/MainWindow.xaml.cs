using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace BeamDesk.HostAgent;

public partial class MainWindow : Window
{
    private const int CaptureFramesPerSecond = 15;
    private readonly PortalClient? _portal;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly WindowsHostCompatibility _compatibility;
    private JoinedSession? _session;
    private CancellationTokenSource? _eventsCts;
    private DisplayCapture? _capture;
    private DisplayInfo? _sharedDisplay;
    private WebRtcSender? _sender;
    private RemoteInputController? _input;
    private readonly List<(string Kind, JsonElement Payload)> _pendingSignals = [];
    private bool _viewPromptShown;
    private bool _controlPromptShown;
    private bool _busy;
    private string _state = "";

    public MainWindow()
    {
        HostLogLoggerFactory.InstallIfRequested();
        InitializeComponent();
        var portalUrl = Environment.GetEnvironmentVariable("BEAMDESK_PORTAL_URL") ?? "https://your-beamdesk-portal.example/";
        if (!portalUrl.EndsWith('/')) portalUrl += "/";
        try { _portal = new PortalClient(new Uri(portalUrl)); }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException) { _portal = null; }

        _compatibility = WindowsHostCompatibility.Evaluate(
            OperatingSystem.IsWindows(),
            Environment.UserInteractive,
            Environment.OSVersion.Version,
            nativeCaptureAdapterAvailable: DisplayCapture.IsSupported() && WebRtcSender.EncoderAvailable(),
            nativeInputAdapterAvailable: true);
        _pollTimer.Tick += async (_, _) => await RefreshAsync();
        EndButton.IsEnabled = false;
        if (_portal is null)
        {
            JoinButton.IsEnabled = CodeInput.IsEnabled = false;
            SetStatus("Portal address invalid", "Set BEAMDESK_PORTAL_URL to the HTTPS address of your BeamDesk portal (http is allowed only for localhost).");
        }
        else if (!_compatibility.CanJoinSupport)
        {
            JoinButton.IsEnabled = CodeInput.IsEnabled = false;
            SetStatus("Windows host unavailable", _compatibility.Detail);
        }
    }

    private async void JoinButton_Click(object sender, RoutedEventArgs e)
    {
        var code = CodeInput.Text.Trim();
        if (_portal is null) return;
        if (string.IsNullOrWhiteSpace(code)) { SetStatus("Enter a support code", "Ask the support person for the temporary code before joining."); return; }
        try
        {
            JoinButton.IsEnabled = false;
            _session = await _portal.JoinAsync(code);
            EndButton.IsEnabled = true;
            CodeInput.IsEnabled = false;
            SetStatus("Connected to support session", "Waiting for a request from the operator. Nothing is shared yet.");
            StartEventStream(_session);
            _pollTimer.Start();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Could not join", ex.Message);
            JoinButton.IsEnabled = true;
        }
    }

    /// <summary>Keeps the live event stream open (with reconnects) for the lifetime of the joined session.</summary>
    private async void StartEventStream(JoinedSession session)
    {
        _eventsCts?.Cancel();
        var cts = _eventsCts = new CancellationTokenSource();
        var failures = 0;
        while (!cts.IsCancellationRequested && _session == session && _portal is not null)
        {
            try
            {
                await foreach (var evt in _portal.StreamEventsAsync(session, cts.Token))
                {
                    failures = 0;
                    if (_session != session) return;
                    await HandleEventAsync(evt);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (PortalRequestException ex) when (ex.StatusCode is 404 or 410) { if (_session == session) ResetSessionUi("Session unavailable", "The attended support session ended or expired. No sharing or remote control is active."); return; }
            catch (Exception ex) { failures++; HostLog.Write($"event stream error: {ex.GetType().Name}: {ex.Message}"); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, 1 << Math.Min(failures, 4))), cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task HandleEventAsync(SseEvent evt)
    {
        HostLog.Write($"event {evt.Event}");
        switch (evt.Event)
        {
            case "session":
                var status = JsonSerializer.Deserialize<SessionStatus>(evt.Data, PortalClient.JsonOptions);
                if (status is not null) ApplyState(status);
                break;
            case "signal":
                using (var doc = JsonDocument.Parse(evt.Data))
                {
                    var root = doc.RootElement;
                    if (root.GetProperty("from").GetString() != "operator") return;
                    var kind = root.GetProperty("kind").GetString() ?? "";
                    var payload = root.GetProperty("payload").Clone();
                    if (_sender is null) { if (_capture is not null && _pendingSignals.Count < 64) _pendingSignals.Add((kind, payload)); return; }
                    await DeliverSignalAsync(kind, payload);
                }
                break;
            case "input":
                if (_input is not { Enabled: true } || _state != "CONTROL_ACTIVE") return;
                var envelope = JsonSerializer.Deserialize<InputEnvelope>(evt.Data, PortalClient.JsonOptions);
                if (envelope is null) return;
                try { _input.Apply(envelope); }
                catch (InvalidOperationException ex) { SetStatus("Remote input blocked by Windows", ex.Message); }
                break;
        }
    }

    private async Task DeliverSignalAsync(string kind, JsonElement payload)
    {
        HostLog.Write($"applying operator signal {kind}");
        try { await _sender!.HandleSignalAsync(kind, payload); }
        catch (Exception ex) { HostLog.Write($"signal {kind} failed: {ex}"); SetStatus("Screen stream could not connect", ex.Message); }
    }

    private async Task RefreshAsync()
    {
        if (_session is null || _portal is null) return;
        try { ApplyState(await _portal.GetSessionAsync(_session)); }
        catch (PortalRequestException ex) when (ex.StatusCode is 404 or 410)
        {
            ResetSessionUi("Session unavailable", "The attended support session ended or expired. No sharing or remote control is active.");
        }
        catch (Exception ex) { SetStatus("Connection status unavailable", ex.Message); }
    }

    private void ApplyState(SessionStatus session)
    {
        if (_session is null) return;
        var previous = _state;
        _state = session.State;
        if (session.State is "ENDED" or "EXPIRED")
        {
            ResetSessionUi(session.State == "ENDED" ? "Session ended" : "Session expired", "No screen sharing or remote control is active.");
            return;
        }
        // The portal is the source of truth: anything other than CONTROL_ACTIVE stops input,
        // and losing view approval stops capture and media immediately.
        if (session.State != "CONTROL_ACTIVE") _input?.Disable();
        if (session.State is not ("VIEW_ACTIVE" or "CONTROL_PENDING" or "CONTROL_ACTIVE") && !(_busy && session.State == "VIEW_PENDING")) StopMedia();

        if (session.State == "VIEW_PENDING" && previous != "VIEW_PENDING") PopulateDisplays();
        ViewPrompt.Visibility = session.State == "VIEW_PENDING" ? Visibility.Visible : Visibility.Collapsed;
        ControlPrompt.Visibility = session.State == "CONTROL_PENDING" ? Visibility.Visible : Visibility.Collapsed;
        PauseButton.Visibility = session.State == "CONTROL_ACTIVE" ? Visibility.Visible : Visibility.Collapsed;
        ActiveBanner.Visibility = session.State is "VIEW_ACTIVE" or "CONTROL_ACTIVE" or "CONTROL_PENDING" ? Visibility.Visible : Visibility.Collapsed;
        var where = _sharedDisplay is null ? "" : $" ({_sharedDisplay})";
        ActiveBannerText.Text = session.State == "CONTROL_ACTIVE"
            ? $"REMOTE CONTROL ACTIVE{where} — Pause or end this session whenever you want."
            : $"SCREEN SHARING ACTIVE{where} — Remote control remains disabled.";
        if (!_busy) SetStatus(session.State.Replace('_', ' '), session.State switch
        {
            "VIEW_PENDING" => "The operator asked to view your screen. Choose a display and decide locally before anything is shared.",
            "CONTROL_PENDING" => "The operator asked for remote control. You can keep the session view-only.",
            "CONTROL_ACTIVE" => "Input is accepted only on the shared display while this window shows remote control active.",
            "VIEW_ACTIVE" => _sender?.Connected == true ? "Your selected display is being streamed with end-to-end transport encryption." : "Your selected display is ready; connecting the encrypted stream to the operator.",
            _ => "Your local consent determines what the operator can do."
        });
        if (session.State == "VIEW_PENDING" && !_viewPromptShown) { _viewPromptShown = true; Activate(); Topmost = true; }
        if (session.State == "CONTROL_PENDING" && !_controlPromptShown) { _controlPromptShown = true; Activate(); Topmost = true; }
        if (session.State is not "VIEW_PENDING" and not "CONTROL_PENDING")
        {
            _viewPromptShown = false;
            _controlPromptShown = false;
            Topmost = false;
        }
    }

    private void PopulateDisplays()
    {
        var displays = Displays.Enumerate();
        DisplaySelect.ItemsSource = displays;
        DisplaySelect.SelectedIndex = displays.Count > 0 ? 0 : -1;
    }

    private async void ApproveView_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _portal is null || _busy) return;
        if (!_compatibility.CanStartView) { SetStatus("Screen viewing unavailable", _compatibility.Detail); return; }
        if (DisplaySelect.SelectedItem is not DisplayInfo display) { SetStatus("Choose a display", "Select which display the support person may see."); return; }
        _busy = true;
        var approved = false;
        try
        {
            // Capture starts only after this explicit local click; if it fails the request stays pending.
            StopMedia();
            _sharedDisplay = display;
            _capture = new DisplayCapture(display, CaptureFramesPerSecond, frame => _sender?.SendFrame(frame));
            ApplyState(await _portal.HostActionAsync(_session, "approve-view"));
            approved = true;
            var iceServers = await _portal.GetIceServersAsync(_session);
            if (_capture is null) return; // revoked or ended while waiting
            var session = _session;
            _sender = new WebRtcSender(iceServers, signal => Dispatcher.InvokeAsync(async () =>
            {
                if (_session != session || _portal is null) return;
                HostLog.Write($"sending host signal {signal.Kind}");
                try { await _portal.SendSignalAsync(session, signal.Kind, signal.Payload); }
                catch (Exception ex) { HostLog.Write($"host signal failed: {ex.Message}"); SetStatus("Screen stream signaling failed", ex.Message); }
            }));
            HostLog.Write($"media sender created with {iceServers.Count} TURN server(s); {_pendingSignals.Count} queued signal(s)");
            _sender.StateChanged += state => HostLog.Write($"peer connection {state}");
            _sender.StateChanged += state => Dispatcher.InvokeAsync(() => { if (_session is not null && !_busy) SetStatus(_state.Replace('_', ' '), $"Encrypted stream: {state}."); });
            foreach (var (kind, payload) in _pendingSignals.ToList()) await DeliverSignalAsync(kind, payload);
            _pendingSignals.Clear();
        }
        catch (PortalRequestException ex) when (ex.StatusCode is 404 or 410)
        {
            ResetSessionUi("Session unavailable", "The attended support session ended or expired. No sharing or remote control is active.");
        }
        catch (Exception ex)
        {
            HostLog.Write($"view start failed: {ex}");
            StopMedia();
            if (approved)
            {
                // Fail closed: the portal already shows view as approved, so end rather than leave a dead session.
                _busy = false;
                await EndSessionAsync();
                SetStatus("Screen sharing could not start", $"{ex.Message} The session was ended so nothing is left half-connected.");
            }
            else SetStatus("Screen sharing could not start", $"{ex.Message} Nothing was shared; the request is still waiting for your decision.");
        }
        finally { _busy = false; }
    }

    private async void ApproveControl_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || _portal is null || _busy) return;
        if (!_compatibility.CanStartControl || _sharedDisplay is null || _capture is null)
        {
            SetStatus("Remote control unavailable", _sharedDisplay is null ? "Screen sharing must be active before control can be approved." : _compatibility.Detail);
            return;
        }
        _busy = true;
        try
        {
            _input?.Disable();
            _input = new RemoteInputController(new Win32InputSink(), _sharedDisplay.Bounds, Displays.VirtualDesktop());
            _input.Enable();
            ApplyState(await _portal.HostActionAsync(_session, "approve-control"));
        }
        catch (Exception ex)
        {
            _input?.Disable();
            _input = null;
            SetStatus("Action could not be completed", ex.Message);
        }
        finally { _busy = false; }
    }

    private async void DenyView_Click(object sender, RoutedEventArgs e) => await HostActionAsync("deny-view");
    private async void DenyControl_Click(object sender, RoutedEventArgs e) => await HostActionAsync("deny-control");

    private async void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        _input?.Disable(); // stop locally first; never wait on the network to regain control
        await HostActionAsync("revoke-control");
    }

    private async Task HostActionAsync(string action)
    {
        if (_session is null || _portal is null) return;
        try { ApplyState(await _portal.HostActionAsync(_session, action)); }
        catch (PortalRequestException ex) when (ex.StatusCode is 404 or 410)
        {
            ResetSessionUi("Session unavailable", "The attended support session ended or expired. No sharing or remote control is active.");
        }
        catch (Exception ex) { SetStatus("Action could not be completed", ex.Message); }
    }

    private async void EndButton_Click(object sender, RoutedEventArgs e) => await EndSessionAsync();

    private async Task EndSessionAsync()
    {
        var session = _session;
        StopMedia();
        try
        {
            if (session is not null && _portal is not null) await _portal.EndAsync(session);
            ResetSessionUi("Session ended", "No screen sharing or remote control is active.");
        }
        catch (Exception ex)
        {
            ResetSessionUi("Local session closed", $"Local sharing was stopped. The portal could not confirm the end request: {ex.Message}");
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_session is not null)
        {
            StopMedia();
            _eventsCts?.Cancel();
            var session = _session;
            _session = null;
            var portal = _portal;
            // Run off the UI thread so the wait cannot deadlock the dispatcher.
            try { if (portal is not null) Task.Run(() => portal.EndAsync(session)).Wait(TimeSpan.FromSeconds(3)); } catch { }
        }
        base.OnClosing(e);
    }

    private void StopMedia()
    {
        _input?.Disable();
        _input = null;
        _capture?.Dispose();
        _capture = null;
        _sender?.Dispose();
        _sender = null;
        _sharedDisplay = null;
        _pendingSignals.Clear();
    }

    private void ResetSessionUi(string title, string detail)
    {
        StopMedia();
        _eventsCts?.Cancel();
        _eventsCts = null;
        _pollTimer.Stop();
        _session = null;
        _state = "";
        _viewPromptShown = false;
        _controlPromptShown = false;
        Topmost = false;
        CodeInput.IsEnabled = _compatibility.CanJoinSupport && _portal is not null;
        CodeInput.Text = "";
        JoinButton.IsEnabled = _compatibility.CanJoinSupport && _portal is not null;
        EndButton.IsEnabled = false;
        ViewPrompt.Visibility = ControlPrompt.Visibility = ActiveBanner.Visibility = PauseButton.Visibility = Visibility.Collapsed;
        SetStatus(title, detail);
    }

    private void SetStatus(string title, string detail) { StatusTitle.Text = title; StatusDetail.Text = detail; }
}
