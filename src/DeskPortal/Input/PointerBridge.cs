using System.Runtime.InteropServices;

namespace DeskLink;

// A native input call already inside Windows cannot be canceled. A new session
// must not start another worker behind one that Windows still holds.
sealed class WheelInjector(TimeSpan timeout, Action<string>? log = null)
{
    readonly SemaphoreSlim idle = new(1, 1);

    public async Task Run(Action inject, CancellationToken token)
    {
        if (!idle.Wait(0)) throw new IOException("Windows is still processing the previous wheel input.");
        var delivery = Task.Run(() =>
        {
            try { token.ThrowIfCancellationRequested(); inject(); }
            finally { idle.Release(); }
        });
        try { await delivery.WaitAsync(timeout, token).ConfigureAwait(false); }
        catch (TimeoutException ex)
        {
            log?.Invoke($"Input  Windows wheel injection did not return within {timeout.TotalMilliseconds:F0} ms");
            throw new IOException("Windows stopped responding to shared wheel input. The sharing session was closed.", ex);
        }
    }
}

// Only a paired session installs these hooks. DeskLink tags its own injected events.
sealed class PointerBridge : IDisposable
{
    static readonly WheelInjector wheelInjector = new(TimeSpan.FromSeconds(3), StallLog.Write);
    sealed class CursorCover : Form
    {
        public const int PositionMessage = 0x8248;
        public Action? PositionRequested;
        public CursorCover()
        {
            FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false; Opacity = 0.02; TopMost = true;
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000080; return p; } }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == PositionMessage) { PositionRequested?.Invoke(); return; }
            if (m.Msg == 0x20) { Win.SetCursor(0); m.Result = 1; return; }
            base.WndProc(ref m);
        }
        public void At(Point point) { Bounds = new Rectangle(point.X - 3, point.Y - 3, 7, 7); Show(); }
    }
    readonly CursorCover cover = new();
    Peer? peer;
    WindowDesk? windows;
    DeskLayout layout;
    EdgeFiles? files;
    public ScreenPointerLayout? Screens { get; private set; }
    DeskLayout Movement => Screens?.Map ?? layout;
    MonitorChoice? Extra => Screens?.Target(remoteTile) is { } extra && (Screens.Group != true || extra.Session.Desktop == null) ? extra : null;
    ComputerSession? selected;
    public ComputerSession? ControlledComputer => remote ? selected : null;
    void SelectComputer(ComputerSession? next)
    {
        if (next == null) return;
        if (selected != next)
        {
            // A press received by a peer still belongs to it after the cursor
            // crosses home. Deliver its outside drag and button-up to the same link.
            if (remotePress) return;
            if (localPress && (files?.Recognized == true || windows?.MovePressTo(next.Windows) == false)) return;
            if (remote) { ReleaseSentKeys(); peer?.Send(Kind.ReleaseInput,0); }
            selected = next; peer = next.Peer; windows = next.Windows; files = next.Files; layout = next.Layout;
        }
        features = next.Active;
    }
    public void UseScreens(ScreenPointerLayout? screens)
    {
        if (ReferenceEquals(Screens,screens))
        {
            if (selected != null && selected.Active != features)
            {
                if (remote) Reclaim();
                features = selected.Active;
            }
            return;
        }
        if (remote) Reclaim();
        if (Screens?.Group == true) { selected = null; peer = null; files = null; windows = null; features = Sharing.None; }
        Screens = screens;
        previousLocal = null;
    }
    readonly Win.Hook mouseHook, keyHook;
    readonly Action<Point> positionCursor;
    Point? pendingWarp;
    bool positionSignaled;
    long lastParkAttempt;
    [ThreadStatic] static bool inMouseReport;
    [ThreadStatic] static bool warping;
    readonly DesktopAvailability? desktop;
    bool displayOff, desktopBlocked, reanchor, allowWakeMove;
    readonly System.Windows.Forms.Timer desktopWatch = new() { Interval = 400 };
    nint mouseHandle, keyHandle;
    bool remote, remotePress, localPress, receivedDrag;
    Sharing features = Sharing.All;
    bool MouseEnabled => peer != null && features.HasFlag(Sharing.Mouse);
    bool FilesEnabled => features.HasFlag(Sharing.Files);
    bool WindowsEnabled => features.HasFlag(Sharing.Windows);
    public void SetSharing(Sharing next)
    {
        if (features == next) return;
        if ((features & ~next & (Sharing.Mouse | Sharing.Windows | Sharing.Files)) != 0)
        {
            if ((remote || remotePress) && (!next.HasFlag(Sharing.Mouse) ||
                (windows?.Dragging == true && !next.HasFlag(Sharing.Windows)) || (files?.Recognized == true && !next.HasFlag(Sharing.Files)))) Reclaim();
            if (MouseEnabled && !next.HasFlag(Sharing.Mouse))
            {
                if (receivedDrag) windows?.CancelDrag();
                receivedDrag = false;
                ReleaseReceived();
            }
        }
        features = next;
    }
    public EdgeActivation Crossing { get; set; }
    public Func<Keys, bool>? RemoteShortcut { get; set; }
    public Func<Keys, bool>? ScreenShortcut { get; set; }
    readonly HashSet<int> shortcutKeys = [];
    bool CrossingAllowed() => Crossing switch
    {
        EdgeActivation.HoldCtrl => Win.Held(Keys.ControlKey),
        EdgeActivation.HoldShift => Win.Held(Keys.ShiftKey),
        _ => true
    };
    Point logical, anchor;
    Point? previousLocal;
    DisplayTile? remoteTile;
    readonly HashSet<int> sentKeys = [], receivedKeys = [], receivedButtons = [], receivedExtraButtons = [];
    // Keys this desktop saw go down and has not yet seen released.
    readonly Dictionary<int, (uint Scan, bool Extended)> localKeys = [];
    public PointerBridge(Peer? peer, WindowDesk? windows, DeskLayout layout, EdgeFiles? files, Action<Point>? moveCursor = null,
        DesktopAvailability? desktop = null)
    {
        this.peer = peer; this.windows = windows; this.layout = layout; this.files = files;
        if (peer == null) features = Sharing.None;
        mouseHook = Mouse;
        keyHook = Key;
        positionCursor = moveCursor ?? Warp;
        cover.PositionRequested = ApplyPendingPosition;
        this.desktop = desktop;
        if (desktop != null)
        {
            desktop.Changed += DesktopChanged;
            desktopWatch.Tick += (_, _) => desktop.Poll();
            DesktopChanged();
        }
    }
    public void InstallHooks()
    {
        Hook();
        if (mouseHandle == 0 || keyHandle == 0) { Dispose(); throw new InvalidOperationException("Windows could not enable shared input."); }
        hooked = true;
        hookWatch.Tick += (_, _) => CheckHooks();
        hookWatch.Start();
        if (desktop != null) desktopWatch.Start();
    }
    void Hook()
    {
        var module = Win.GetModuleHandle(null);
        mouseHandle = Win.SetWindowsHookEx(14, mouseHook, module, 0);
        keyHandle = Win.SetWindowsHookEx(13, keyHook, module, 0);
        lastHookTick = Environment.TickCount;
    }
    // Windows removes a low-level hook, without notice, when its callback overruns the
    // system timeout. Input that arrives with no callback means that happened.
    readonly System.Windows.Forms.Timer hookWatch = new() { Interval = 2000 };
    bool hooked;
    int lastHookTick;
    void CheckHooks()
    {
        if (!hooked || desktopBlocked) return;
        var input = new Win.LastInput { Size = Marshal.SizeOf<Win.LastInput>() };
        if (!Win.GetLastInputInfo(ref input)) return;
        int now = Environment.TickCount;
        uint sinceInput = unchecked((uint)now - input.Time), sinceHook = unchecked((uint)(now - lastHookTick));
        if (mouseHandle != 0 && keyHandle != 0 && sinceHook <= sinceInput + 1500) { hookWatch.Interval = 2000; return; }
        RefreshHooks();
        // Input to an elevated window never reaches these hooks either. Check less often while that lasts.
        hookWatch.Interval = Math.Min(hookWatch.Interval * 2, 30000);
    }
    void RefreshHooks()
    {
        if (mouseHandle != 0) Win.UnhookWindowsHookEx(mouseHandle);
        if (keyHandle != 0) Win.UnhookWindowsHookEx(keyHandle);
        Hook();
    }
    void DesktopChanged() => SetDesktopState(desktop!.DisplayOff, desktop.Blocked);
    void SetDesktopState(bool off, bool blocked)
    {
        if (displayOff == off && desktopBlocked == blocked) return;
        bool wasBlocked = desktopBlocked, wasOff = displayOff;
        displayOff = off; desktopBlocked = blocked;
        allowWakeMove = off && !blocked;
        previousLocal = null;
        reanchor = remote;
        if (blocked || off)
        {
            cover.Hide();
            if (remote || remotePress) { ReleaseSentKeys(); if (Extra is { } extra) extra.Session.EndPointer(); else peer?.Send(Kind.ReleaseInput, 0); }
            if (receivedDrag || windows?.CaptionPressed == true || windows?.Dragging == true) windows?.CancelDrag();
            files?.Reset();
            heldButtons.Clear(); localKeys.Clear(); shortcutKeys.Clear();
            localPress = remotePress = receivedDrag = false;
        }
        if (!blocked)
        {
            if (wasBlocked) ReleaseReceived();
            if ((wasBlocked || (wasOff && !off)) && hooked) RefreshHooks();
        }
    }
    nint Mouse(int code, nint w, nint l)
    {
        lastHookTick = Environment.TickCount;
        if (code >= 0 && !warping)
        {
            var m = Marshal.PtrToStructure<Win.MouseData>(l);
            Point? before = remote && w == Win.Move && (m.Flags & 1) == 0 && Win.GetCursorPos(out var accepted) ? accepted : null;
            if (RouteMouseReport(m, (int)w, before)) return 1;
        }
        return Win.CallNextHookEx(0, code, w, l);
    }
    internal bool RouteMouseReport(Win.MouseData report, int message, Point? cursorBefore = null)
    {
        // Smooth-wheel drivers can synthesize fractional wheel reports. Only
        // accept those while this mouse controls the peer. Our own injections
        // and lower-integrity injections must never travel back across the link.
        if (report.Extra is Win.Tag or Win.ProjectionTag || (report.Flags & 2) != 0) return false;
        if ((report.Flags & 1) != 0 && !(remote && (MouseEnabled || Extra != null) && message is Win.Wheel or Win.HorizontalWheel)) return false;
        if (message == Win.Move && pendingWarp.HasValue && (!remote || cursorBefore == null)) return true;
        bool previous = inMouseReport;
        inMouseReport = true;
        try { return Physical(report.Point, message, (short)(report.Data >> 16), cursorBefore); }
        finally { inMouseReport = previous; if (!previous) SignalPendingPosition(); }
    }
    // Windows can deliver a hook while another peer's injected move is still on
    // the stack. Queue the anchor until the callback returns to the message loop.
    void MoveCursor(Point point)
    {
        if (!inMouseReport)
        {
            pendingWarp = null;
            positionCursor(point);
            return;
        }
        pendingWarp = point;
        lastParkAttempt = Environment.TickCount64;
        SignalPendingPosition();
    }
    void SignalPendingPosition()
    {
        if (positionSignaled || pendingWarp == null || cover.IsDisposed) return;
        positionSignaled = true;
        nint handle = cover.Handle;
        // Native caption tracking filters posted WinForms callbacks. A notification
        // sent from another thread also reaches that loop, without injecting in the hook.
        ThreadPool.QueueUserWorkItem(_ => Win.SendNotifyMessage(handle, CursorCover.PositionMessage, 0, 0));
    }
    void ApplyPendingPosition()
    {
        positionSignaled = false;
        if (inMouseReport || warping || pendingWarp is not { } target) return;
        pendingWarp = null;
        positionCursor(target);
    }
    void Warp(Point p)
    {
        warping = true;
        try { InjectMove(p, layout.Local); }
        finally { warping = false; SignalPendingPosition(); }
    }
    static void InjectMove(Point p, Rectangle desktop)
    {
        uint x = (uint)Math.Clamp(((long)(p.X - desktop.Left) * 65536 + 32768) / desktop.Width, 0, 65535);
        uint y = (uint)Math.Clamp(((long)(p.Y - desktop.Top) * 65536 + 32768) / desktop.Height, 0, 65535);
        Win.mouse_event(0xC001, x, y, 0, Win.Tag);
    }
    internal bool Physical(Point p, int msg, int data, Point? cursorBefore = null)
    {
        var map = Movement;
        if (Screens?.Group == true && !remote)
        {
            ComputerSession? owner = null;
            if (msg == Win.LeftDown && Control.FromHandle(Win.GetAncestor(Win.WindowFromPoint(p),2)) is StreamWindow view)
                owner = Screens.Computers.FirstOrDefault(c => c.Windows.OwnsView(view));
            SelectComputer(owner ?? Screens.NearestComputer(map.ToWorld(p)));
        }
        if (desktopBlocked) { desktop?.WakeGesture(); return false; }
        if (remote && allowWakeMove && msg == Win.Move)
        {
            // Windows must see a real movement to wake a powered-down local display.
            // The next report re-centres the local cursor, preserving the peer position.
            allowWakeMove = false;
            return false;
        }
        if (remote && reanchor)
        {
            reanchor = false;
            cover.At(anchor);
            MoveCursor(anchor);
            if (msg == Win.Move)
            {
                if (Extra is { } extra) SendExtra(extra, Win.Move, 0);
                else
                {
                    var saved = remoteTile!.ToNative(logical);
                    peer?.Send(Kind.Mouse, new MouseSample(saved.X, saved.Y, Win.Move, 0));
                }
                return true;
            }
        }
        bool wasRemote = remote;
        bool returnedHome = false;
        var before = Extra;
        if (remote && msg == Win.Move)
        {
            // The low-level report is Windows' proposed position. A drag or focus
            // change can leave the last accepted position far from the requested anchor.
            var origin = cursorBefore ?? anchor;
            var next = map.Walk(remoteTile!, logical, new(logical.X + p.X - origin.X, logical.Y + p.Y - origin.Y));
            var after = Screens?.Target(next.Tile);
            if (after?.Session.Desktop is { } nextComputer && Screens!.Group)
            {
                if (selected != nextComputer && (remotePress || localPress || heldButtons.Count != 0 || !nextComputer.Active.HasFlag(Sharing.Mouse)))
                    next = (remoteTile!,map.Clamp(remoteTile!.Desk,next.Point));
                else SelectComputer(nextComputer);
                after = null;
            }
            if (before != after && (before != null || after != null))
            {
                bool dragging = remotePress || localPress || heldButtons.Count != 0;
                if ((!next.Tile.Here && after == null && !MouseEnabled) || dragging)
                    next = (remoteTile!,map.Clamp(remoteTile!.Desk,next.Point));
                else
                {
                    ReleaseSentKeys();
                    if (before != null) before.Session.EndPointer();
                    else peer?.Send(Kind.ReleaseInput,0);
                }
            }
            logical = next.Point;
            remoteTile = next.Tile;
            if (next.Tile.Here)
            {
                remote = false;
                cover.Hide();
                previousLocal = next.Tile.ToNative(logical);
                MoveCursor(previousLocal.Value);
                ReleaseSentKeys();
                returnedHome = true;
            }
            else if (cursorBefore.HasValue && origin != anchor && pendingWarp == null &&
                Environment.TickCount64 - lastParkAttempt >= 120)
                MoveCursor(anchor);
        }
        else if (!remote)
        {
            var nativeTile = map.LocalTile(p);
            logical = nativeTile.ToDesk(p);
            bool remapped = false;
            if (msg == Win.Move)
            {
                var origin = previousLocal ?? p;
                var tile = map.LocalTile(origin);
                var start = tile.ToDesk(origin);
                var target = tile.ToDesk(p);
                // Windows clips hardware motion at outer edges. Supply that last pixel when the report reaches the edge.
                var r = tile.Desk;
                if (target.X == r.Right-1 && p.X >= origin.X && (p.X != origin.X || p.Y == origin.Y)) target.X++;
                else if (target.X == r.Left && p.X <= origin.X && (p.X != origin.X || p.Y == origin.Y)) target.X--;
                if (target.Y == r.Bottom-1 && p.Y >= origin.Y && (p.Y != origin.Y || p.X == origin.X)) target.Y++;
                else if (target.Y == r.Top && p.Y <= origin.Y && (p.Y != origin.Y || p.X == origin.X)) target.Y--;
                var step = map.Walk(tile,start,target);
                var near = map.Clamp(r,target);
                var extra = Screens?.Target(step.Tile);
                if (extra?.Session.Desktop is { } destinationComputer && Screens!.Group)
                {
                    SelectComputer(destinationComputer);
                    if (selected != destinationComputer) step = (tile,near);
                    extra = null;
                }
                var approach = step.Tile == tile ? step.Point : near;
                if (WindowsEnabled) windows!.Approach(Screens?.PrimaryPoint(tile,approach) ?? approach, extra == null && !step.Tile.Here);
                bool carry = extra != null ? !localPress && heldButtons.Count == 0 && CrossingAllowed() :
                    (MouseEnabled && !localPress && CrossingAllowed()) || (WindowsEnabled && windows!.Dragging) || (FilesEnabled && files!.Recognized);
                if (!step.Tile.Here && carry)
                {
                    remote = true; remoteTile = step.Tile; logical = step.Point;
                    anchor = new(tile.Native.Left + tile.Native.Width / 2, tile.Native.Top + tile.Native.Height / 2);
                    if (localPress && FilesEnabled && files!.Recognized) files.Begin(anchor);
                    else cover.At(anchor);
                    MoveCursor(anchor);
                    if (MouseEnabled || extra != null) ReleaseLocalKeys();
                }
                else if (map.Editable && step.Tile.Here && (Screens != null || MouseEnabled || windows?.Dragging == true || files?.Recognized == true))
                {
                    var physical = step.Tile.ToNative(step.Point);
                    logical = step.Point;
                    if (physical != p) { MoveCursor(physical); remapped = true; }
                    previousLocal = physical;
                }
            }
            if (!remapped) previousLocal = remote ? null : p;
            wasRemote |= remapped; // A tagged warp already delivered the corrected native position.
        }
        if (msg is Win.LeftDown or Win.RightDown or Win.MiddleDown or Win.XDown) heldButtons.Add((msg,data));
        if (msg is Win.LeftUp or Win.RightUp or Win.MiddleUp or Win.XUp) heldButtons.Remove((msg-1,data));
        if (msg == Win.LeftDown) { remotePress = remote; localPress = !remote; }
        if (Extra is { } destination && remote)
        {
            SendExtra(destination,msg,data);
            if (msg == Win.LeftUp) remotePress = localPress = false;
            return true;
        }
        var primaryPoint = Screens?.PrimaryPoint(remote ? remoteTile! : map.HomeTile(logical),logical) ?? logical;
        bool dragFromPeer = remotePress;
        bool owned = !dragFromPeer && ((FilesEnabled && files!.Route(primaryPoint, msg, remote)) ||
            (WindowsEnabled && windows!.Route(primaryPoint, msg, remote)));
        if (FilesEnabled && !remote && !dragFromPeer)
            files!.Track(primaryPoint, localPress && windows?.Dragging != true && windows?.CaptionPressed != true && msg != Win.LeftUp);
        if (MouseEnabled && (remote || dragFromPeer))
        {
            var q = layout.ToPeer(primaryPoint);
            // When moving a local title bar, the peer only needs a cursor; the real button belongs to the drag.
            if (!owned || msg == Win.Move)
                peer!.Send(Kind.Mouse, new MouseSample(q.X, q.Y, msg, data, layout.Editable && !remote ? primaryPoint : null));
        }
        // The window owner needs the crossing coordinate while its native title-bar
        // drag is still active. ReleaseInput is an ordering barrier in the input queue.
        if (returnedHome && before == null) peer?.Send(Kind.ReleaseInput, 0);
        if (msg == Win.LeftUp)
        {
            localPress = remotePress = false;
            if (remote && !MouseEnabled) Reclaim();
        }
        // Windows computes the next hardware delta from its last accepted cursor
        // position. Swallow the title-bar button, but let local motion advance.
        return remote || wasRemote || (msg != Win.Move && (dragFromPeer || owned));
    }
    readonly HashSet<(int Message,int Data)> heldButtons = [];
    void SendExtra(MonitorChoice target, int message, int data, int modifiers = 0)
    {
        var bounds = remoteTile!.Desk;
        target.Session.PointAt(target.Monitor, new(logical.X-bounds.X,logical.Y-bounds.Y),message,data,modifiers);
    }
    nint Key(int code, nint w, nint l)
    {
        lastHookTick = Environment.TickCount;
        if (code >= 0 && desktopBlocked) desktop?.WakeGesture();
        if (code >= 0 && !desktopBlocked)
        {
            var k = Marshal.PtrToStructure<Win.KeyboardData>(l);
            bool up = (k.Flags & 0x80) != 0;
            int key = (int)k.Key;
            if ((k.Flags & 16) == 0 && shortcutKeys.Contains(key))
            {
                if (up) shortcutKeys.Remove(key);
                return 1;
            }
            if ((k.Flags & 16) == 0 && remote && (MouseEnabled || Extra != null))
            {
                var shortcut = Extra == null ? RemoteShortcut : ScreenShortcut;
                if (!up && !sentKeys.Contains(key) && shortcut != null && !sentKeys.Contains(0x5B) && !sentKeys.Contains(0x5C))
                {
                    Keys chord = (Keys)key;
                    if (HeldOnPeer(0x11, 0xA2, 0xA3)) chord |= Keys.Control;
                    if (HeldOnPeer(0x12, 0xA4, 0xA5)) chord |= Keys.Alt;
                    if (HeldOnPeer(0x10, 0xA0, 0xA1)) chord |= Keys.Shift;
                    if (shortcut(chord)) { shortcutKeys.Add(key); return 1; }
                }
                if (up) sentKeys.Remove((int)k.Key); else sentKeys.Add((int)k.Key);
                if (Extra is { } extra) SendExtra(extra, (int)w,key, (int)((k.Scan << 16) | ((k.Flags & 1) << 24)));
                else peer!.Send(Kind.Key, new KeySample((int)k.Key, (int)k.Scan, up, (k.Flags & 1) != 0));
                return 1;
            }
            if ((k.Flags & 16) == 0 && k.Key is >= 1 and <= 254)
            {
                if (up) localKeys.Remove((int)k.Key); else localKeys[(int)k.Key] = (k.Scan, (k.Flags & 1) != 0);
            }
        }
        return Win.CallNextHookEx(0, code, w, l);
    }
    bool HeldOnPeer(int generic, int left, int right) => sentKeys.Contains(generic) || sentKeys.Contains(left) || sentKeys.Contains(right);
    public void BringPointerBack() { if (remote) Reclaim(); }
    public void PeerPointerStopped(MonitorSession session) { if (Extra?.Session == session) Reclaim(); }
    // The keyboard follows the pointer across the edge. A key held during the crossing
    // has its release sent to the peer, so release it here first or it stays down.
    void ReleaseLocalKeys()
    {
        var held = localKeys.Where(k => Win.GetAsyncKeyState(k.Key) < 0).ToArray();
        localKeys.Clear();
        if (held.Length == 0) return;
        // An unassigned key between press and release keeps a lone Alt or Windows key from opening a menu.
        if (held.Any(k => k.Key is 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C))
        {
            Win.keybd_event(0xE8, 0, 0, Win.Tag);
            Win.keybd_event(0xE8, 0, 2, Win.Tag);
        }
        foreach (var (key, (scan, extended)) in held)
            Win.keybd_event((byte)key, (byte)scan, 2u | (extended ? 1u : 0), Win.Tag);
    }
    public Task Receive(MouseSample m)
    {
        if (!MouseEnabled || peer == null || windows == null || files == null) return Task.CompletedTask;
        if (m.OutsideDesk == null) desktop?.RemoteActivity();
        if (desktopBlocked)
        {
            if (desktop?.CanWakeSaver == true && m.Message == Win.Move && m.OutsideDesk == null)
                MoveCursor(layout.FromWire(new(m.X, m.Y)));
            return Task.CompletedTask;
        }
        bool wheel = m.Message is Win.Wheel or Win.HorizontalWheel;
        var point = layout.FromWire(new(m.X, m.Y));
        bool outside = m.OutsideDesk.HasValue || !layout.Local.Contains(point);
        if (remote) Reclaim(returnCursor: !wheel || outside);
        var desk = m.OutsideDesk ?? layout.ToWorld(point);
        if (outside && FilesEnabled && files.Recognized) files.Begin(Cursor.Position);
        if (!outside)
        {
            if (!wheel) MoveCursor(point);
            previousLocal = point;
        }
        bool owned = (FilesEnabled && files.Route(desk, m.Message, outside)) || (WindowsEnabled && windows.Route(desk, m.Message, outside));
        if (m.Message == Win.LeftDown) receivedDrag = windows.Dragging || windows.CaptionPressed;
        if (m.Message == Win.LeftUp) receivedDrag = false;
        if (FilesEnabled && !outside) files.Track(desk, !windows.Dragging && !windows.CaptionPressed && (receivedButtons.Contains(Win.LeftUp) || m.Message == Win.LeftDown) && m.Message != Win.LeftUp);
        if (owned || outside) return Task.CompletedTask;
        uint flag = Win.MouseFlag(m.Message);
        if (flag == 0) return Task.CompletedTask;
        if (wheel)
        {
            // Windows can call the low-level mouse hook while processing injected input.
            // Keep its UI thread pumping, even if the native wheel call stalls.
            var desktop = layout.Local;
            var token = peer.Token;
            return wheelInjector.Run(() =>
            {
                if (Cursor.Position != point) InjectMove(point, desktop);
                token.ThrowIfCancellationRequested();
                Win.mouse_event(flag, 0, 0, m.Data, Win.Tag);
            }, token);
        }
        if (m.Message is Win.XDown or Win.XUp && m.Data is not (1 or 2)) return Task.CompletedTask;
        if (m.Message is Win.LeftDown or Win.RightDown or Win.MiddleDown) receivedButtons.Add(m.Message + 1);
        if (m.Message is Win.LeftUp or Win.RightUp or Win.MiddleUp) receivedButtons.Remove(m.Message);
        if (m.Message == Win.XDown) receivedExtraButtons.Add(m.Data);
        if (m.Message == Win.XUp) receivedExtraButtons.Remove(m.Data);
        Win.mouse_event(flag, 0, 0, m.Data, Win.Tag);
        return Task.CompletedTask;
    }
    public void Receive(KeySample k)
    {
        if (!MouseEnabled || k.Key is < 1 or > 254) return;
        desktop?.RemoteActivity();
        if (desktopBlocked) return;
        if (k.Up) receivedKeys.Remove(k.Key); else receivedKeys.Add(k.Key);
        Win.keybd_event((byte)k.Key, (byte)k.Scan, (k.Up ? 2u : 0) | (k.Extended ? 1u : 0), Win.Tag);
    }
    public void ReleaseReceived()
    {
        foreach (int key in receivedKeys) Win.keybd_event((byte)key, 0, 2, Win.Tag);
        foreach (int up in receivedButtons) Win.mouse_event(Win.MouseFlag(up), 0, 0, 0, Win.Tag);
        foreach (int button in receivedExtraButtons) Win.mouse_event(Win.MouseFlag(Win.XUp), 0, 0, button, Win.Tag);
        receivedKeys.Clear(); receivedButtons.Clear(); receivedExtraButtons.Clear();
    }
    void ReleaseSentKeys()
    {
        if (Extra == null) foreach (var key in sentKeys) peer?.Send(Kind.Key, new KeySample(key, 0, true, false));
        sentKeys.Clear();
    }
    public void Reclaim(bool returnCursor = true)
    {
        cover.Hide();
        ReleaseSentKeys();
        if (Extra is { } extra) extra.Session.EndPointer();
        else peer?.Send(Kind.ReleaseInput, 0);
        if (remote && returnCursor)
        {
            var home = Movement.HomeTile(logical);
            MoveCursor(home.ToNative(Movement.Clamp(home.Desk,logical)));
        }
        previousLocal = null; remoteTile = null; reanchor = false;
        remote = remotePress = localPress = false;
        heldButtons.Clear();
    }
    public void Recover()
    {
        Reclaim(); files?.Reset(); windows?.RestoreAll(); peer?.Send(Kind.RecoverWindows, 0);
    }
    public void Dispose()
    {
        hooked = false;
        pendingWarp = null;
        if (desktop != null) desktop.Changed -= DesktopChanged;
        desktopWatch.Dispose();
        hookWatch.Dispose();
        if (mouseHandle != 0) Win.UnhookWindowsHookEx(mouseHandle);
        if (keyHandle != 0) Win.UnhookWindowsHookEx(keyHandle);
        mouseHandle = keyHandle = 0;
        Reclaim();
        ReleaseReceived();
        cover.Dispose();
    }
}
