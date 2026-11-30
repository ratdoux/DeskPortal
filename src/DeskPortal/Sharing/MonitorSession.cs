namespace DeskLink;

sealed record MonitorRequest(Guid Id, string Display, bool PointerOnly = false);
sealed record MonitorChoice(MonitorSession Session, DisplayInfo Monitor, int Number)
{
    public override string ToString() => $"{Session.Name} ({Session.Address})   ·   Display {Number}   ·   {Monitor.Bounds.Width} × {Monitor.Bounds.Height}{(Monitor.Primary ? "   ·   Primary" : "")}";
}

// One instance belongs to one confirmed TLS session. IDs and permissions never cross peers.
sealed class MonitorSession(Peer peer, string name, DisplayInfo[] displays, Control owner, MonitorInput input,
    Action<string> status, Action changed, bool pointerOnly = false, DesktopAvailability? desktop = null) : IDisposable
{
    sealed record View(string Display, StreamWindow Window, ReceivedVideo Video);
    sealed class Source(string display, CaptureStream? capture, Rectangle bounds)
    {
        public string Display = display;
        public CaptureStream? Capture = capture;
        public Rectangle Bounds = bounds;
        public MonitorInput.Controller? Controller;
        public CancellationTokenRegistration Disconnect;
    }
    readonly Dictionary<Guid, View> views = [];
    readonly Dictionary<Guid, Source> sources = [];
    Sharing permissions;
    StreamOptions options = new();
    bool closed;
    Guid edgeId;
    string? edgeDisplay;
    bool ownsEdgeId;
    public Action? PointerStopped { get; set; }
    public string Name => name;
    public ComputerSession? Desktop { get; set; }
    public Guid Node { get; set; }
    public IEnumerable<MonitorChoice> Inventory => displays.Select((d,i) => new MonitorChoice(this,d,i+1));
    public System.Net.IPAddress? Address => peer.RemoteAddress;
    public bool Available => !closed && permissions.HasFlag(Sharing.Windows);
    public int Sending => sources.Values.Count(s => s.Capture != null);
    public bool CanPoint => !closed && permissions.HasFlag(Sharing.Mouse) && (pointerOnly || Available);
    public IEnumerable<MonitorChoice> PointerDisplays => CanPoint ? displays.Select((d,i) => new MonitorChoice(this,d,i+1)) : [];
    public IEnumerable<MonitorChoice> Choices => Available ? displays.Select((d, i) => new MonitorChoice(this, d, i + 1)) : [];
    public static bool Handles(Kind kind) => kind is Kind.MonitorRequest or Kind.MonitorClose or Kind.MonitorFrame or
        Kind.MonitorInput or Kind.MonitorRelease or Kind.MonitorVisibility;

    public void Configure(Sharing features, StreamOptions stream)
    {
        permissions = features; options = stream;
        if (!CanPoint) EndPointer();
        if (!Available) foreach (var id in views.Keys.ToArray()) Close(id, true);
        foreach (var (id, source) in sources.ToArray())
        {
            if (source.Capture == null ? !CanPoint : !Available) { Close(id, true); continue; }
            if (source.Capture != null) source.Capture.Options = stream;
            if (!features.HasFlag(Sharing.Mouse)) Revoke(source);
        }
    }
    public void PointAt(DisplayInfo display, Point offset, int message, int data, int modifiers = 0)
    {
        if (!CanPoint) return;
        if (edgeDisplay != display.Id)
        {
            EndPointer();
            edgeDisplay = display.Id;
            edgeId = views.FirstOrDefault(v => v.Value.Display == display.Id).Key;
            ownsEdgeId = edgeId == Guid.Empty;
            if (ownsEdgeId)
            {
                edgeId = Guid.NewGuid();
                peer.Send(Kind.MonitorRequest, new MonitorRequest(edgeId, display.Id, PointerOnly: pointerOnly));
                // Older peers implement monitor input through a projection. Pause its video immediately.
                if (!pointerOnly) peer.Send(Kind.MonitorVisibility, new ViewVisibility(edgeId, false));
            }
        }
        static int Fraction(int p, int span) => span <= 1 ? 0 : (int)(65535L * Math.Clamp(p, 0, span - 1) / (span - 1));
        peer.Send(Kind.MonitorInput, new WindowEvent(edgeId, message, Fraction(offset.X,display.Bounds.Width),
            Fraction(offset.Y,display.Bounds.Height), data, modifiers));
    }
    public void EndPointer()
    {
        if (edgeId == Guid.Empty) return;
        peer.Send(ownsEdgeId ? Kind.MonitorClose : Kind.MonitorRelease, edgeId);
        edgeId = Guid.Empty; edgeDisplay = null; ownsEdgeId = false;
    }
    public void Open(DisplayInfo display, Rectangle work)
    {
        if (!Available || !displays.Contains(display)) return;
        if (views.Values.FirstOrDefault(v => v.Display == display.Id) is { } existing)
        {
            if (existing.Window.WindowState == FormWindowState.Minimized) existing.Window.WindowState = FormWindowState.Normal;
            existing.Window.Activate(); return;
        }
        if (views.Count >= 8) { status("Close a projection before opening another."); return; }
        if (edgeDisplay == display.Id) EndPointer();
        Guid id = Guid.NewGuid();
        var info = new ViewInfo(id, $"{name} · Display {Array.IndexOf(displays, display) + 1}", 0, 0, display.Bounds.Width, display.Bounds.Height, Resizable: true);
        var view = new StreamWindow(peer, info, _ => Close(id, true), status, monitor: true);
        var video = new ReceivedVideo();
        view.Uncovered = w => { if (!video.Presented) w.Display(video); };
        views.Add(id, new(display.Id, view, video));
        var area = Rectangle.Inflate(work, -work.Width / 16, -work.Height / 16);
        view.PlaceBounds(area, true, true, false);
        view.Show(); view.ReleaseDragPriority(); view.Activate();
        peer.Send(Kind.MonitorRequest, new MonitorRequest(id, display.Id));
    }
    void Start(MonitorRequest request)
    {
        if (request.Id == Guid.Empty || sources.ContainsKey(request.Id) || views.ContainsKey(request.Id))
            throw new InvalidDataException("Duplicate projection ID.");
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == request.Display);
        if ((request.PointerOnly ? !permissions.HasFlag(Sharing.Mouse) : !Available) || screen == null || sources.Count >= 9 ||
            sources.Values.Any(s => s.Display == request.Display && (s.Capture == null) == request.PointerOnly))
        { peer.Send(Kind.MonitorClose, request.Id); return; }
        var bounds = screen.Bounds;
        if (request.PointerOnly)
        {
            sources.Add(request.Id, new(screen.DeviceName, null, bounds));
            return;
        }
        var handle = Win.MonitorFromPoint(bounds.Location, 0);
        if (handle == 0) { peer.Send(Kind.MonitorClose, request.Id); return; }
        var capture = new CaptureStream(handle, (bytes, token) => peer.Frame(request.Id, bytes, token, monitor: true),
            _ => { }, reason =>
            {
                try { owner.BeginInvoke(() => { if (!closed) { Close(request.Id, true); status($"Screen capture stopped. {reason}"); } }); }
                catch (InvalidOperationException) { }
            }, false, options, peer.VideoDecoders, token => peer.WaitForFrameSpace(request.Id, token), screen.DeviceName, monitor: true);
        sources.Add(request.Id, new(screen.DeviceName, capture, bounds));
        changed();
    }
    public async Task Receive(Packet packet, ControlDispatchWindow controls)
    {
        if (closed) return;
        switch (packet.Kind)
        {
            case Kind.MonitorRequest: Start(packet.Read<MonitorRequest>()); break;
            case Kind.MonitorClose: Close(packet.Read<Guid>(), false); break;
            case Kind.MonitorVisibility:
                var visibility = packet.Read<ViewVisibility>();
                if (sources.TryGetValue(visibility.Id, out var source) && source.Capture != null) source.Capture.Paused = !visibility.Visible;
                break;
            case Kind.MonitorRelease:
                controls.TrackingOwnPress = false;
                if (sources.TryGetValue(packet.Read<Guid>(), out var released) && released.Controller is { } held) input.Post(held, null);
                break;
            case Kind.MonitorInput:
                var e = packet.Read<WindowEvent>();
                if (permissions.HasFlag(Sharing.Mouse) && sources.TryGetValue(e.Id, out var target) && (target.Capture == null || Available))
                {
                    desktop?.RemoteActivity();
                    if (desktop?.Blocked == true) break;
                    if (e.Message == Win.LeftDown)
                        controls.TrackingOwnPress = controls.OwnsWindowAt(MonitorGeometry.ToDesktop(target.Bounds, e.X, e.Y));
                    else if (e.Message == Win.LeftUp) controls.TrackingOwnPress = false;
                    if (target.Controller == null)
                    {
                        var controller = new MonitorInput.Controller(target.Bounds, SystemInformation.VirtualScreen, error =>
                        {
                            try { owner.BeginInvoke(() => { if (!closed) { Close(e.Id, true); status(error); } }); }
                            catch (InvalidOperationException) { }
                        });
                        target.Controller = controller;
                        target.Disconnect = peer.Token.Register(() => { controller.Revoked = true; input.Post(controller, null); });
                    }
                    input.Post(target.Controller, e);
                }
                break;
            case Kind.MonitorFrame:
                if (!Available || !views.TryGetValue(packet.Id, out var view)) break;
                try
                {
                    var surface = view.Window.PreparePresentation(packet.Data);
                    await view.Video.Decode(packet.Data, surface, view.Window.NeedsFirstPicture);
                    if (views.ContainsKey(packet.Id)) view.Window.Display(view.Video, surface != 0);
                }
                catch (Exception ex) when (!closed) { Close(packet.Id, true); status($"Could not display {name}. {ex.Message}"); }
                break;
            default: throw new InvalidDataException("Unexpected projection message.");
        }
    }
    void Revoke(Source source)
    {
        if (source.Controller is not { } controller) return;
        source.Disconnect.Dispose();
        controller.Revoked = true; input.Post(controller, null); source.Controller = null;
    }
    void Close(Guid id, bool notify)
    {
        if (edgeId == id)
        {
            edgeId = Guid.Empty; edgeDisplay = null; ownsEdgeId = false;
            PointerStopped?.Invoke();
        }
        if (sources.Remove(id, out var source))
        { Revoke(source); source.Capture?.Dispose(); if (source.Capture != null) changed(); }
        else if (views.Remove(id, out var view)) { view.Window.End(); view.Video.Dispose(); }
        else return;
        if (notify) peer.Send(Kind.MonitorClose, id);
    }
    public void StopAll()
    {
        EndPointer();
        foreach (var id in sources.Keys.Concat(views.Keys).ToArray()) Close(id, !closed);
    }
    public void StopSending()
    {
        foreach (var (id, source) in sources.ToArray()) if (source.Capture != null) Close(id, true);
    }
    public void Dispose() { closed = true; StopAll(); Desktop?.Dispose(); Desktop = null; }
}
