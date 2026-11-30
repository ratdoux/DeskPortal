using System.Net;
using System.Collections.Concurrent;
namespace DeskLink;

static class ProjectionChecks
{
    static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
    static async Task Until(Func<bool> condition, string reason)
    {
        var end = Environment.TickCount64 + 12000;
        while (!condition())
        {
            if (Environment.TickCount64 >= end) throw new TimeoutException(reason);
            await Task.Delay(20);
        }
    }

    // Three isolated loopback interfaces run the production listener, two-sided comparison,
    // split TLS channels, per-peer policy and disconnect handling. No firewall rule is installed.
    public static int Run(bool capture, bool recordInput = false)
    {
        Exception? failure = null;
        using var owner = new Form { ShowInTaskbar = false, Opacity = 0, Size = new(50, 50) };
        owner.Shown += async (_, _) =>
        {
            try { await Check(owner, capture, recordInput); }
            catch (Exception ex) { failure = ex; }
            finally { owner.Close(); }
        };
        Application.Run(owner);
        if (failure == null) return 0;
        Console.Error.WriteLine(failure); return 1;
    }
    static async Task Check(Form owner, bool capture, bool recordInput)
    {
        var a = IPAddress.Loopback;
        var b = IPAddress.Parse("127.0.0.2"); var c = IPAddress.Parse("127.0.0.3");
        var codes = new List<string>();
        var initial = new DeskSettings { Stream = new(FrameCodec.H264, 12, Mbps: 6) };
        var rightSettings = initial;
        var reports = recordInput ? new ConcurrentQueue<MonitorInput.Input>() : null;
        using var input = new MonitorInput(reports == null ? null : reports.Enqueue);
        var thirdInput = new ConcurrentQueue<MonitorInput.Input>();
        using var thirdAdapter = new MonitorInput(thirdInput.Enqueue);
        using var storage = new MeshStorage();
        ScreenPeers Node(Func<DeskSettings> settings, MonitorInput? adapter = null) => new(owner, Guid.NewGuid(), settings, adapter ?? input, Console.WriteLine, () => { },
            (_, code, _) => { codes.Add(code); return Task.FromResult(true); })
            { SystemClipboard = new TestClipboard(), ReceivedDirectory = Path.Combine(storage.Root,Guid.NewGuid().ToString("N")) };
        using var hub = Node(() => initial); using var left = Node(() => initial); using var right = Node(() => rightSettings,thirdAdapter);
        int port = hub.ListenOn(new(a, 0), [b, c]);
        left.ListenOn(new(b, port), [a]); right.ListenOn(new(c, port), [a]);
        var main = new NearbyComputer(Guid.NewGuid(), "Main", b);
        var saved = ComputerRow.List([main], null, null, hub);
        Require(saved.Length == 2 && saved.Single(r => r.Address.Equals(b)).Nearby == main &&
            saved.Single(r => r.Address.Equals(c)).Status == "Saved", "Dashboard distinguishes saved and discovered PCs");
        var first = hub.Connect(b); var second = hub.Connect(c); Task lateral = Task.CompletedTask;
        try
        {
            await Until(() => hub.Sessions.Count() == 2 && left.Sessions.Any() && right.Sessions.Any(), "Two simultaneous screen pairs");
            Require(codes.Count == 4 && codes.GroupBy(s => s).All(g => g.Count() % 2 == 0), "Independent confirmation codes differed");
            var paired = ComputerRow.List([], b, main.Name, hub);
            Require(paired.Length == 2 && paired[0].Address.Equals(b) && paired[0].Status == "Connected" &&
                paired[1].Address.Equals(c) && paired[1].Name == Environment.MachineName && paired[1].Status == "Connected",
                "Dashboard keeps the third PC visible while the main pair is connected and discovery is empty");
            var choices = hub.Sessions.SelectMany(s => s.Choices).ToArray();
            await CheckGroupPointer(hub,left,right,a,b,c);
            Require(choices.Length == Screen.AllScreens.Length * 2, "Each peer contributes its own monitor inventory");
            var work = Screen.PrimaryScreen!.WorkingArea;
            using (var picker = new MonitorPicker(work, initial.Appearance, _ => { }))
            {
                picker.UpdateChoices(choices); picker.Show();
                Require(Math.Abs(picker.Left + picker.Width / 2 - (work.Left + work.Width / 2)) <= 1 &&
                    Math.Abs(picker.Top + picker.Height / 2 - (work.Top + work.Height / 2)) <= 1, "Picker center");
                picker.Close();
            }
            rightSettings = initial with { Features = Sharing.Mouse };
            right.SettingsChanged();
            await Until(() => hub.Sessions.Count(s => s.Available) == 1, "Permission change should affect only one peer");
            await CheckEdgePointer(hub.Sessions.Single(s => !s.Available), right.Sessions.Single(), thirdInput);
            rightSettings = initial with { Features = Sharing.Windows };
            right.SettingsChanged();
            await Until(() => !hub.Sessions.Single(s => Equals(s.Address,c)).PointerDisplays.Any(), "Mouse permission removes the physical route");
            var session = hub.Sessions.Single(s => Equals(s.Address,b));
            if (capture) await CheckCapture(session, left.Sessions.Single(), reports);
            var invitations = new Dictionary<ScreenPeers,ComputerIntroduction>();
            foreach (var pc in new[] { left,right })
                pc.GroupMessage = (_,p) => { if (p.Kind == Kind.IntroduceComputer) invitations[pc] = p.Read<ComputerIntroduction>(); };
            DeskForm.Introduce(hub.Sessions.ToArray(),[]);
            await Until(() => invitations.Count == 2,"Both peers received an introduction");
            Require(invitations[left].Address == c.ToString() && invitations[right].Address == b.ToString(),"Introductions contain direct addresses");
            left.ListenOn(new(b,port),[a,c]); right.ListenOn(new(c,port),[a,b]);
            var invite = invitations[left];
            lateral = left.Connect(c,expected:new(invite.Node,invite.Name,c));
            await Until(() => left.Session(c)?.Desktop != null && right.Session(b)?.Desktop != null,"Direct pair after introduction");
            Require(codes.Count == 6 && codes[4] == codes[5],"Direct pair compared a separate matching code");
            left.Disconnect(a);
            await Until(() => hub.Sessions.Count() == 1, "Disconnect one of two peers");
            var remaining = ComputerRow.List([], null, null, hub);
            Require(remaining.Single(r => r.Address.Equals(b)).Status == "Saved" &&
                remaining.Single(r => r.Address.Equals(c)).Status == "Connected", "Dashboard reflects each peer disconnect independently");
            rightSettings = initial; right.SettingsChanged();
            await Until(() => hub.Sessions.Single().Available, "Remaining peer can resume sharing");
            hub.DisconnectAll();
            await Until(() => left.Sessions.Count() == 1 && right.Sessions.Count() == 1 &&
                left.Session(c)?.Desktop?.Active == Sharing.All && right.Session(b)?.Desktop?.Active == Sharing.All,"Direct pair remains after the introducing computer leaves");
            await CheckDirectSharing(left,right,c,b,storage.Root);
            await CheckDirectSharing(right,left,b,c,storage.Root);
            Console.WriteLine("PASS  After the introducing PC disconnected, both remaining PCs exchanged clipboard text, byte-verified files and presented window frames in both directions.");
            Console.WriteLine("PASS  Three loopback PCs paired concurrently with matching codes, separate monitor inventories, a centered picker and independent permission and disconnect handling.");
        }
        finally { hub.DisconnectAll(); left.DisconnectAll(); right.DisconnectAll(); await Task.WhenAll(first, second,lateral); }
        await CheckMainPair();
    }
    sealed class MeshStorage : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory("DeskPortal-mesh-").FullName;
        public void Dispose() => Directory.Delete(Root,true);
    }
    static async Task CheckGroupPointer(ScreenPeers sender,ScreenPeers left,ScreenPeers right,IPAddress local,IPAddress first,IPAddress second)
    {
        var area = new Rectangle(0,0,160,100);
        var recipients = new List<IPAddress>();
        var one = sender.Session(first)!; var two = sender.Session(second)!;
        var localDesk = new DesktopTopology(area,[new("home",area,true)]);
        var choices = new[] { one,two }.Select(s => new MonitorChoice(s,new("test screen",area,true),1)).ToArray();
        var group = new ScreenPointerLayout(localDesk,null,null,choices,false);
        using var bridge = new PointerBridge(null,null,group.Map,null,_ => { });
        bridge.UseScreens(group);
        // Observe delivered input on the two real links without moving the desktop's physical cursor.
        var receiver1 = left.Session(local)!.Desktop!; var receiver2 = right.Session(local)!.Desktop!;
        receiver1.Input.SetSharing(Sharing.None); receiver2.Input.SetSharing(Sharing.None);
        left.RemotePointer = _ => recipients.Add(first); right.RemotePointer = _ => recipients.Add(second);
        bool Move(int x) => bridge.Physical(new(x,50),Win.Move,0);
        try
        {
            Move(150); Move(159);
            await Until(() => recipients.Contains(first),"Group mouse entered the first peer");
            Move(158); Move(158); Move(90);
            await Until(() => recipients.Contains(second),"Group mouse crossed directly to the other peer");
            Require(bridge.ControlledComputer == two.Desktop,"Group pointer owner at second peer");
            Move(48); Move(5); Move(5); Move(5);
            Require(bridge.ControlledComputer == null,"Group mouse returned to its home computer");
            Console.WriteLine("PASS  Full-sharing mouse crossed from FAST through one peer into the other and back, with motion delivered on each peer's own input connection.");
            var positions = group.Map.Plan.There.Select(p => p with { X = p.Id.StartsWith(first + "/") ? area.Width : -area.Width }).ToArray();
            group.Map.Apply(new(group.Map.Plan.Here,positions));
            group.UpdateComputers();
            var received = new List<(IPAddress Peer, MouseSample Mouse)>();
            left.RemotePointer = m => received.Add((first,m));
            right.RemotePointer = m => received.Add((second,m));
            foreach (int direction in new[] { 1,-1 })
            {
                var destination = direction == 1 ? first : second;
                int entry = direction == 1 ? 0 : area.Width-1;
                int edge = area.Width-1-entry;
                Move(80); Move(edge);
                await Until(() => received.Any(v => v.Peer.Equals(destination) && v.Mouse.X == entry && v.Mouse.Y == 50),"Enter intended peer");
                // Windows has kept the source cursor near the edge and away from its
                // requested anchor. Only the incremental motion belongs on the wire.
                var accepted = new Point(edge-direction,50+direction*28);
                for (int i=0;i<8;i++)
                    bridge.RouteMouseReport(new Win.MouseData { Point=accepted + new Size(direction,direction*2) },Win.Move,accepted);
                await Until(() => received.Any(v => v.Peer.Equals(destination) && v.Mouse.X == entry+direction*8 && v.Mouse.Y == 50+direction*16),
                    "A displaced source anchor must not throw the peer pointer into a corner");
                bridge.Physical(new(80,50),Win.LeftDown,0);
                Move(80-direction*24);
                Require(bridge.ControlledComputer == null,"Drag crossed back to its home PC");
                int farSide = direction == 1 ? 12 : area.Width-12;
                Move(farSide);
                bridge.Physical(new(farSide,50),Win.LeftUp,0);
                await Until(() => received.Any(v => v.Peer.Equals(destination) && v.Mouse.Message == Win.LeftUp && v.Mouse.OutsideDesk.HasValue),
                    "The peer that received the drag press must receive the release after crossing home");
                Require(!received.Any(v => !v.Peer.Equals(destination) && v.Mouse.Message == Win.LeftUp),"Release reached the wrong PC");
                // Click a different local window before selecting the opposite peer.
                bridge.Physical(new(80,50),Win.LeftDown,0); bridge.Physical(new(80,50),Win.LeftUp,0);
                received.Clear();
            }
            Console.WriteLine("PASS  Both peers received the exact cursor delta with a displaced anchor, and each return drag released on its original connection.");
        }
        finally
        {
            left.RemotePointer = right.RemotePointer = null;
            receiver1.Input.SetSharing(receiver1.Active); receiver2.Input.SetSharing(receiver2.Active);
        }
    }
    sealed class TestClipboard : IClipboardAccess
    {
        DataObject? value;
        public IDataObject? Read() => value;
        public void Write(DataObject data) => value = data;
    }
    static async Task CheckDirectSharing(ScreenPeers sender,ScreenPeers receiver,IPAddress destination,IPAddress source,string root)
    {
        var tx = sender.Session(destination)!.Desktop!; var rx = receiver.Session(source)!.Desktop!;
        var id = Guid.NewGuid();
        string message = id.ToString("N");
        var data = new DataObject(); data.SetData(DataFormats.UnicodeText,message);
        sender.SystemClipboard!.Write(data); tx.Clipboard.Observe();
        await Until(() => Equals(receiver.SystemClipboard!.Read()?.GetData(DataFormats.UnicodeText),message),"Direct clipboard delivery");
        string file = Path.Combine(root,message + ".bin");
        byte[] payload = id.ToByteArray(); File.WriteAllBytes(file,payload);
        tx.Clipboard.SendFiles([file]);
        string? Received() => rx.Clipboard.History.SelectMany(h => h.Paths ?? []).FirstOrDefault(p => Path.GetFileName(p) == Path.GetFileName(file));
        await Until(() => Received() != null,"Direct file delivery");
        Require(File.ReadAllBytes(Received()!).SequenceEqual(payload),"Direct file content mismatch");
        tx.Peer.Send(Kind.Window,new ViewInfo(id,"Mesh window",40,40,320,220,DropPoint:new(40,40)));
        using var picture = new Bitmap(320,220); using var bytes = new MemoryStream();
        picture.Save(bytes,System.Drawing.Imaging.ImageFormat.Png); tx.Peer.Frame(id,bytes.ToArray());
        await Until(() => rx.Windows.FindView(id)?.Visible == true && rx.Windows.LatestImage(id) != null,"Direct streamed window frame");
        tx.Peer.Send(Kind.EndWindow,id);
        await Until(() => rx.Windows.FindView(id) == null,"Direct window close");
    }
    static async Task CheckEdgePointer(MonitorSession third, MonitorSession receiver, ConcurrentQueue<MonitorInput.Input> injected)
    {
        var target = third.PointerDisplays.First();
        var area = new Rectangle(0,0,160,100);
        var local = new DesktopTopology(area,[new("local",area,true)]);
        var main = new DeskLayout(area,area.Size,true,local.Displays,[new("main",area,true)]);
        var all = new ScreenPointerLayout(local,main,"Main",[target],false);
        var plan = all.Map.Plan;
        var thirdTile = all.Map.Tiles.Single(t => all.Target(t) != null);
        all.Map.Apply(plan with { There = plan.There.Select(p => p.Id == thirdTile.Display.Id ? p with { X = 320,Y = 0 } : p).ToArray() });
        using var board = new TileBoard(all.Map,"Main",all.Labels);
        Require(board.Names.Contains($"{third.Name} · {target.Number}") && board.Names.Contains("Main · 1"), "Both peer names appear in the layout editor");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var invitation = new Invitation(IPAddress.Loopback,0);
        var accept = invitation.Accept(timeout.Token);
        using var other = await Invitation.Join("127.0.0.1",invitation.Code,timeout.Token,invitation.ListeningPort);
        using var primary = await accept;
        var mainMouse = new ConcurrentQueue<MouseSample>();
        var outgoing = Task.Run(() => primary.Run(_ => Task.CompletedTask));
        var incoming = Task.Run(() => other.Run(p => { if (p.Kind == Kind.Mouse) mainMouse.Enqueue(p.Read<MouseSample>()); return Task.CompletedTask; }));
        var warps = new List<Point>();
        using var bridge = new PointerBridge(primary,null,main,null,warps.Add);
        bridge.SetSharing(Sharing.Mouse);
        bridge.UseScreens(all);
        try
        {
            bool Move(int x) => bridge.Physical(new(x,50),Win.Move,0);
            Move(150); Require(Move(159),"FAST to main edge");
            await Until(() => !mainMouse.IsEmpty,"Main peer receives the crossing");
            Move(158); Move(158); Move(96);
            await Until(() => injected.Any(i => i.Type == 0 && i.Data.Mouse.Flags == 0xc001),"Main to third PC physical pointer");
            bridge.Physical(new(80,50),Win.LeftDown,0); bridge.Physical(new(80,50),Win.LeftUp,0);
            bridge.Physical(new(80,50),Win.Wheel,-120);
            await Until(() => injected.Any(i => i.Data.Mouse.Flags == 0xc003) && injected.Any(i => i.Data.Mouse.Flags == 0xc005) &&
                injected.Any(i => i.Data.Mouse.Flags == 0xc801 && i.Data.Mouse.Data == unchecked((uint)-120)), "Click and wheel reach the third PC");
            third.PointAt(target.Monitor,new(12,50),0x100,(int)Keys.F8,0);
            await Until(() => injected.Any(i => i.Type == 1 && i.Data.Key.Key == (int)Keys.F8),"Third PC receives key");
            Move(45);
            await Until(() => injected.Any(i => i.Type == 1 && i.Data.Key.Key == (int)Keys.F8 && (i.Data.Key.Flags & 2) != 0),
                "Leaving the third PC releases its held key");
            Move(5); Move(5);
            Require(warps.Last().X is >= 0 and < 160 && !Move(120),"Pointer returned to FAST");
            Require(mainMouse.All(m => m.Message == Win.Move) && receiver.Sending == 0, "Third PC input stays on its own link without capture");
            Console.WriteLine("PASS  FAST to main peer to third PC and back. Physical edge input delivered clicks, wheel and held-key release with video disabled.");
        }
        finally { primary.Dispose(); other.Dispose(); try { await Task.WhenAll(incoming,outgoing); } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { } }
    }
    static async Task CheckMainPair()
    {
        using var form = new DeskForm(false) { Opacity = 0, ShowInTaskbar = false };
        form.UseSettings(new DeskSettings { Features = Sharing.Mouse | Sharing.Windows });
        form.Show();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var invitation = new Invitation(IPAddress.Loopback, 0);
        var accept = invitation.Accept(timeout.Token);
        using var remote = await Invitation.Join("127.0.0.1", invitation.Code, timeout.Token, invitation.ListeningPort);
        using var local = await accept;
        var requests = new ConcurrentQueue<MonitorRequest>();
        var returns = new ConcurrentQueue<ReturnInfo>();
        var mouse = new ConcurrentQueue<MouseSample>();
        var reader = Task.Run(() => remote.Run(p =>
        {
            if (p.Kind == Kind.MonitorRequest) requests.Enqueue(p.Read<MonitorRequest>());
            if (p.Kind == Kind.ReturnWindow) returns.Enqueue(p.Read<ReturnInfo>());
            if (p.Kind == Kind.Mouse) mouse.Enqueue(p.Read<MouseSample>());
            return Task.CompletedTask;
        }));
        var session = form.RunSession(local, timeout.Token);
        try
        {
            var screen = new DisplayInfo("Test display", new(0, 0, 1280, 720), true);
            remote.Send(Kind.Hello, new DeskHello(2, "ScreenTest", 1280, 720, true, Sharing.Mouse | Sharing.Windows,
                Displays: [screen], LayoutNode: Guid.NewGuid(), MonitorProjection: true, WindowIcons: true));
            await Until(() => form.ScreenLayout != null, "Main peer hello");
            remote.Send(Kind.MonitorPicker, true);
            await Until(() => !requests.IsEmpty, "Forwarded shortcut on the pointer's PC");
            Require(requests.TryDequeue(out var req) && req.Display == screen.Id, "Open sole monitor directly");
            remote.Send(Kind.MonitorClose, req!.Id);
            var id = Guid.NewGuid();
            var desktop = SystemInformation.VirtualScreen;
            var area = Screen.PrimaryScreen!.WorkingArea;
            var position = new Point(area.Left - desktop.Left + 50, area.Top - desktop.Top + 70);
            remote.Send(Kind.Window, new ViewInfo(id, "Toolbar test", position.X, position.Y, 320, 220,
                DropPoint: position, Resizable: true));
            using var picture = new Bitmap(320, 220); using var bytes = new MemoryStream();
            picture.Save(bytes, System.Drawing.Imaging.ImageFormat.Png);
            remote.Frame(id, bytes.ToArray());
            StreamWindow? Window() => Application.OpenForms.OfType<StreamWindow>().FirstOrDefault(w => w.Id == id);
            await Until(() => Window()?.Visible == true, "Normal streamed window toolbar");
            var view = Window()!;
            await CheckWindowIcon(form, view, remote);
            var buttons = view.Controls.OfType<Panel>().Single().Controls.OfType<Button>().ToArray();
            buttons.Single(b => b.AccessibleName == "Tile on the left").PerformClick();
            Require(view.Bounds == DeskSettings.Place(TileMode.LeftHalf, view.Bounds, area, true), "Normal window tiles on viewer");
            buttons.Single(b => b.AccessibleName == "Send window back").PerformClick();
            await Until(() => returns.Any(r => r.Id == id && r.X == int.MinValue), "Send-back command for original window");
            remote.Send(Kind.EndWindow, id);
            await Until(() => view.IsDisposed, "Streamed window cleanup");
            Console.WriteLine("PASS  Primary pair opens the sole monitor on a forwarded shortcut. Normal window toolbar tiles locally and sends the original home.");
            await CheckWake(form, local, mouse);
            var original = DesktopTopology.Read();
            var changed = original with { Bounds = original.Bounds with { Width = original.Bounds.Width + 1 } };
            form.ObserveTopology(changed);
            form.ObserveTopology(original with { Displays = original.Displays.Reverse().ToArray() });
            Require(form.ScreenLayout != null, "Transient power or reordered inventory disconnected the pair");
            form.ObserveTopology(changed); form.ObserveTopology(changed);
            Require(form.ScreenLayout == null, "A persistent layout change must invalidate the old shared edges");
        }
        finally
        {
            form.Close(); remote.Dispose(); local.Dispose();
            try { await Task.WhenAll(session, reader); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
    static async Task CheckWake(Form owner, Peer peer, ConcurrentQueue<MouseSample> reports)
    {
        using (var stream = new CaptureStream(owner.Handle, (_,_) => 0, _ => { }, _ => { }, true, new(), 0, prepare:true))
        {
            Require(!stream.HoldingStreamPower,"Preparing a capture must allow display sleep");
            stream.Share();
            Require(stream.HoldingStreamPower,"A shared window must acquire a Windows display and system power request");
            stream.Paused = true;
            Require(!stream.HoldingStreamPower,"Minimizing the viewer must release its power request");
            stream.Paused = false;
            Require(stream.HoldingStreamPower,"Restoring the viewer must reacquire its power request");
            stream.Dispose();
            stream.Paused = false;
            Require(!stream.HoldingStreamPower,"A disposed stream must release its request permanently");
            await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Console.WriteLine("PASS  Windows power requests follow stream visibility and are released when the viewer closes.");
        var layout = new DeskLayout(new Rectangle(50, 60, 400, 300), new Size(500, 300), true);
        using var desk = new WindowDesk(owner, peer, layout, _ => { });
        using var clip = new SharedClipboard(peer, _ => { }, () => { });
        using var files = new EdgeFiles(layout, peer, clip, _ => { });
        Point anchor = default;
        int activity = 0;
        var desktop = new DesktopAvailability(() => activity++);
        desktop.SetInputSharing(true);
        Require(desktop.HoldingInputPower,"A paired mouse keeps its receiver running while the panel is dark");
        desktop.SetInputSharing(true);
        desktop.SetInputSharing(false);
        Require(!desktop.HoldingInputPower,"Disconnecting the final mouse peer releases the system request");
        using var pointer = new PointerBridge(peer, desk, layout, files, p => anchor = p, desktop);
        pointer.SetSharing(Sharing.Mouse);
        bool Report(int x) => pointer.RouteMouseReport(new Win.MouseData { Point = new(x,180) },Win.Move);
        Report(400);
        Require(Report(449) && anchor == default, "Entering a peer must return from the low-level hook before injecting a cursor warp");
        Require(Report(449) && anchor == default, "Motion before the queued warp must not advance the remote pointer");
        Require(PumpSentUntil(() => anchor != default),"A caption loop that filters posted callbacks must still apply its deferred anchor");
        pointer.Physical(anchor + new Size(160, 0), Win.Move, 0);
        await Until(() => reports.Any(m => m.X == 160), "Set initial remote cursor");
        Point parked = anchor;
        foreach (bool saver in new[] { false, true })
        {
            reports.Clear();
            if (saver) desktop.ObserveInputDesktop(true, true); else ReportDisplayPower(desktop, 0);
            Require(!pointer.Physical(new(51, 61), Win.Move, 0), "Windows must see the wake gesture");
            if (saver) Require(!pointer.Physical(new(52, 62), Win.LeftDown, 0), "Screensaver must retain local button input");
            if (saver) desktop.ObserveInputDesktop(false, true); else ReportDisplayPower(desktop, 1);
            Require(pointer.Physical(new(52, 62), Win.Move, 0) && anchor == parked, "Re-anchor the displaced pointer on wake");
            await Until(() => reports.Any(m => m.Message == Win.Move && m.X == 160), "Retain remote cursor position after wake");
            pointer.Physical(anchor + new Size(11, 0), Win.Move, 0);
            pointer.Physical(anchor, Win.LeftDown, 0); pointer.Physical(anchor, Win.LeftUp, 0);
            await Until(() => reports.Any(m => m.Message == Win.LeftUp && m.X == 171), "Remote movement and click after wake");
            pointer.Physical(anchor - new Size(11, 0), Win.Move, 0);
            await Until(() => reports.LastOrDefault()?.X == 160, "Return to baseline position");
        }
        pointer.Physical(anchor - new Size(205, 0), Win.Move, 0);
        Require(!pointer.Physical(anchor, Win.Move, 0), "Still able to cross back normally");
        ReportDisplayPower(desktop,0);
        desktop.ObserveInputDesktop(false,false);
        var beforeBlockedMove = anchor;
        await pointer.Receive(new MouseSample(25,20,Win.Move,0));
        await pointer.Receive(new MouseSample(30,22,Win.Move,0));
        Require(activity == 1 && anchor == beforeBlockedMove,"Wake a dark display once without moving the pointer on a protected desktop");
        desktop.ObserveInputDesktop(false,true);
        ReportDisplayPower(desktop,1);
        await pointer.Receive(new MouseSample(30,22,Win.Move,0));
        Require(anchor == layout.FromWire(new(30,22)), "Remote pointer resumed after display wake");
        ReportDisplayPower(desktop,0);
        await pointer.Receive(new MouseSample(31,22,Win.Move,0));
        Require(activity == 2,"The next display-off transition accepts the first wake gesture immediately");
        Console.WriteLine("PASS  The receiver requests a display wake, throttles repeated moves and preserves the lock boundary.");
        Console.WriteLine("PASS  Display-off and screensaver transitions preserve remote pointer ownership, coordinates, clicks and return crossing.");
    }
    static unsafe void ReportDisplayPower(DesktopAvailability desktop, int value)
    {
        Span<byte> payload = stackalloc byte[24];
        new Guid("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5").TryWriteBytes(payload);
        BitConverter.TryWriteBytes(payload[16..], sizeof(int));
        BitConverter.TryWriteBytes(payload[20..], value);
        fixed (byte* bytes = payload) desktop.Message(0x218, 0x8013, (nint)bytes);
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    static extern unsafe bool PeekWithoutDispatch(void* message, nint window, uint first, uint last, uint remove);
    static unsafe bool PumpSentUntil(Func<bool> applied)
    {
        // Peek dispatches cross-thread sent messages. Leave all posted messages in
        // the queue, as can happen while Windows is tracking a title bar.
        byte* message = stackalloc byte[64];
        long end = Environment.TickCount64+2000;
        while (!applied() && Environment.TickCount64 < end)
        {
            PeekWithoutDispatch(message,0,0,0,0);
            if (!applied()) Thread.Sleep(1);
        }
        return applied();
    }
    static async Task CheckWindowIcon(Form source, StreamWindow view, Peer remote)
    {
        using var sample = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(sample)) g.Clear(Color.Crimson);
        using var fixtureIcon = StreamAppIcon.FromBitmap(sample);
        source.Icon = fixtureIcon;
        var hwnd = source.Handle;
        var pixels = await Task.Run(() => StreamAppIcon.Read(hwnd));
        Require(pixels?.Length == StreamAppIcon.Bytes, "Read original source HWND icon");
        // Compare the source colour and the DeskPortal mark on the shell-facing HICON.
        using var expected = StreamAppIcon.Compose(pixels);
        using var bitmap = expected.ToBitmap();
        bool Red(Color c) => c.R > 180 && c.G < 105 && c.B < 105;
        var center = bitmap.GetPixel(bitmap.Width / 3, bitmap.Height / 3);
        Require(Red(center), $"Read the source window's chosen icon (captured BGRA {string.Join(",", pixels!.Skip(4 * (16 * StreamAppIcon.Side + 16)).Take(4))}, composed {center})");
        var fallback = view.Icon;
        TaskbarChecks.VerifyIdentity(view);
        remote.Send(Kind.WindowIcon, new WindowIcon(view.Id, pixels!));
        await Until(() => view.Icon != fallback, "Apply icon received on the paired connection");
        Require(Win.SendMessageTimeout(view.Handle, 0x7f, 1, 0, 2, 200, out var native) != 0 && native != 0, "Window exposes a taskbar HICON");
        using var shellIcon = Icon.FromHandle(native);
        using var actual = shellIcon.ToBitmap();
        Require(Enumerable.Range(0, actual.Width / 2).Any(x => Red(actual.GetPixel(x, actual.Height / 2))), "Windows sees the source icon");
        Require(Enumerable.Range(actual.Width / 2, actual.Width - actual.Width / 2).Any(x =>
            Enumerable.Range(actual.Height / 2, actual.Height - actual.Height / 2).Any(y => {
                var c = actual.GetPixel(x, y); return c.G > 175 && c.R < 140 && c.B > 130;
            })), "Windows sees the DeskPortal mark on the remote app icon");
        Console.WriteLine("PASS  A source HWND's icon crossed the paired connection and Windows returned the badged taskbar icon.");
        source.Icon = null;
    }
    static async Task CheckCapture(MonitorSession session, MonitorSession source, ConcurrentQueue<MonitorInput.Input>? reports)
    {
        var screen = Screen.PrimaryScreen!;
        var choice = session.Choices.First(m => m.Monitor.Primary);
        bool hasCursor = Win.GetCursorPos(out var originalCursor);
        Require(reports != null || (hasCursor && Win.GetForegroundWindow() != 0),
            "The desktop interaction check requires an unlocked interactive Windows desktop.");
        StallLog.Timing = true;
        using var fixture = new Form { Text = "DeskPortal projection fixture", FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual, Bounds = screen.Bounds, BackColor = Color.Teal, TopMost = true, KeyPreview = true };
        int clicks = 0, keys = 0;
        fixture.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) clicks++; };
        fixture.KeyDown += (_, e) => { if (e.KeyCode == Keys.F8) keys++; };
        fixture.Show(); fixture.Refresh();
        try
        {
            session.Open(choice.Monitor, screen.WorkingArea);
            var window = Application.OpenForms.OfType<StreamWindow>().Single(w => w.IsMonitor);
            await Until(() => window.TakePaintedFrames() > 0, "Receive and present a captured monitor frame");
            var buttons = window.Controls.OfType<Panel>().Single().Controls.OfType<Button>().ToArray();
            buttons.Single(b => b.AccessibleName == "Tile on the left").PerformClick();
            Require(window.Bounds == DeskSettings.Place(TileMode.LeftHalf, window.Bounds, screen.WorkingArea, true),
                $"Tile on the viewing monitor's left, got {window.Bounds} in {screen.WorkingArea}");
            buttons.Single(b => b.AccessibleName == "Tile on the right").PerformClick();
            Require(window.Bounds == DeskSettings.Place(TileMode.RightHalf, window.Bounds, screen.WorkingArea, true), "Tile on the viewing monitor's right");
            // Only click our own test surface. Keep the target away from the projection on the right.
            var picture = MonitorGeometry.Fit(window.ClientSize, screen.Bounds.Size, window.Controls.OfType<Panel>().Single().Height);
            var client = new Point(picture.Left + picture.Width / 8, picture.Top + picture.Height / 2);
            var target = MonitorGeometry.ToDesktop(screen.Bounds, (int)(65535L * (client.X - picture.X) / (picture.Width - 1)),
                (int)(65535L * (client.Y - picture.Y) / (picture.Height - 1)));
            Require(Win.WindowFromPoint(target) == fixture.Handle, "Projection input test target must be the fixture");
            Win.PostMessage(window.Handle, Win.LeftDown, 1, Win.Packed(client));
            Win.PostMessage(window.Handle, Win.LeftUp, 0, Win.Packed(client));
            await Until(() => reports == null ? clicks == 1 :
                reports.Any(r => r.Type == 0 && r.Data.Mouse.Flags == 0xC003) && reports.Any(r => r.Type == 0 && r.Data.Mouse.Flags == 0xC005),
                "Forwarded click on monitor fixture");
            Require(reports != null || Win.GetForegroundWindow() == fixture.Handle, "Projection typing test target must be the fixture");
            Win.PostMessage(window.Handle, 0x100, (int)Keys.F8, 0x420001);
            Win.PostMessage(window.Handle, 0x101, (int)Keys.F8, unchecked((int)0xc0420001));
            await Until(() => reports == null ? keys == 1 : reports.Any(r => r.Type == 1 && r.Data.Key.Key == (int)Keys.F8 && r.Data.Key.Flags == 2),
                "Forwarded key on monitor fixture");
            buttons.Single(b => b.AccessibleName == "Close projection").PerformClick();
            await Until(() => source.Sending == 0 && window.IsDisposed, "Projection toolbar should end capture");
            Console.WriteLine("PASS  Native whole-monitor capture, TLS video presentation, viewer-side tiling and toolbar close. " +
                (reports == null ? "The fixture received a Windows click and F8." : "Click and F8 reached the source Windows input adapter."));
        }
        finally { session.StopAll(); source.StopAll(); fixture.Close(); if (reports == null && hasCursor) Cursor.Position = originalCursor; }
    }
}
