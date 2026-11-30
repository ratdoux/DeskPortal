namespace DeskLink;

// Desktop state belongs to the authenticated link. A disconnect restores only
// the windows and held input owned by that computer.
sealed class ComputerSession : IDisposable
{
    public readonly Peer Peer;
    public readonly DeskLayout Layout;
    public readonly WindowDesk Windows;
    public readonly SharedClipboard Clipboard;
    public readonly EdgeFiles Files;
    public readonly PointerBridge Input;
    public readonly SessionPerformance Performance;
    public Sharing Active { get; private set; }
    public Sharing Remote { get; private set; }
    Sharing acknowledged, requested;
    long revision;
    public ComputerSession(Form owner, Peer peer, DeskHello hello, DeskSettings settings, Action<string> status,
        Action historyChanged, DesktopAvailability? availability,IClipboardAccess? systemClipboard,string? receivedDirectory)
    {
        Peer = peer;
        var local = DesktopTopology.Read();
        Layout = new(local.Bounds,new(hello.Width,hello.Height),true,local.Displays,hello.Displays!);
        peer.VideoDecoders = hello.VideoDecoders; peer.WindowIcons = hello.WindowIcons;
        peer.CaptionUpdates = hello.CaptionUpdates; peer.ViewVisibility = hello.ViewVisibility; peer.LatencyProbe = hello.LatencyProbe;
        Windows = new(owner,peer,Layout,status,availability);
        Clipboard = new(peer,status,historyChanged,receivedDirectory,systemClipboard);
        Files = new(Layout,peer,Clipboard,status); Clipboard.TakeDropDestination = Files.TakeDestination;
        Input = new(peer,Windows,Layout,Files,desktop:availability);
        Performance = new(peer,Windows,hello.Name); Performance.Start();
        Remote = hello.Features; acknowledged = requested = settings.Features;
        Configure(settings);
    }
    public void Configure(DeskSettings settings)
    {
        if (requested != settings.Features)
        {
            requested = settings.Features; acknowledged &= requested;
            Peer.Send(Kind.SharingChanged,new SharingUpdate(++revision,requested));
        }
        var previous = Active;
        Active = requested & Remote & acknowledged & Sharing.All;
        Input.SetSharing(Active);
        Windows.SetCaptureEnabled(Active.HasFlag(Sharing.Windows));
        if ((previous & ~Active).HasFlag(Sharing.Windows)) Windows.StopSharing();
        if ((previous & ~Active).HasFlag(Sharing.Files)) Files.CancelSharing();
        Windows.Tiling = settings.Tiling; Windows.ConfigureStream(settings.Stream);
        Clipboard.SetSharing(Active);
    }
    public bool UpdatePolicy(Packet p)
    {
        var transfer = Sharing.Files | Sharing.Clipboard;
        var mask = !Peer.Split ? Sharing.All : p.Kind is Kind.TransferSharingChanged or Kind.TransferSharingAck ?
            transfer : Sharing.Mouse | Sharing.Windows;
        switch (p.Kind)
        {
            case Kind.SharingChanged: case Kind.TransferSharingChanged:
                var update = p.Read<SharingUpdate>();
                Remote = (Remote & ~mask) | (update.Features & mask);
                Peer.Send(p.Kind == Kind.SharingChanged ? Kind.SharingAck : Kind.TransferSharingAck,update.Revision);
                return true;
            case Kind.SharingAck: case Kind.TransferSharingAck:
                if (p.Read<long>() == revision) acknowledged = (acknowledged & ~mask) | (requested & mask);
                return true;
            default: return false;
        }
    }
    public async Task Receive(Packet p, ControlDispatchWindow controls)
    {
        switch (p.Kind)
        {
            case Kind.TimedPing: return;
            case Kind.Mouse:
                var m = p.Read<MouseSample>();
                if (m.Message == Win.LeftDown) controls.TrackingOwnPress = !m.OutsideDesk.HasValue && controls.OwnsWindowAt(Layout.FromWire(new(m.X,m.Y)));
                else if (m.Message == Win.LeftUp) controls.TrackingOwnPress = false;
                await Input.Receive(m); return;
            case Kind.Key: Input.Receive(p.Read<KeySample>()); return;
            case Kind.ReleaseInput: controls.TrackingOwnPress = false; Input.ReleaseReceived(); return;
            case Kind.RecoverWindows: Input.ReleaseReceived(); Files.Reset(); Windows.RestoreAll(); return;
            case Kind.FileDropQuery: if (Active.HasFlag(Sharing.Files)) Files.Query(p.Read<DropQuery>()); return;
            case Kind.FileDropReply: if (Active.HasFlag(Sharing.Files)) Files.Reply(p.Read<DropReply>()); return;
            case Kind.Clip: Clipboard.Receive(p.Read<Clip>()); return;
            case Kind.FileStart: case Kind.FileChunk: case Kind.FileEnd: case Kind.FileCancel: Clipboard.FilePacket(p); return;
            case Kind.WindowInput: if (Active.HasFlag(Sharing.Windows)) await Windows.Input(p.Read<WindowEvent>(),p.ReceivedAt); return;
            case Kind.Frame: if (Active.HasFlag(Sharing.Windows)) await Windows.Frame(p); return;
            default:
                if (Active.HasFlag(Sharing.Windows)) DispatchWindow(Peer,Windows,Layout,p);
                return;
        }
    }
    internal static void DispatchWindow(Peer session,WindowDesk windows,DeskLayout layout,Packet p)
    {
        switch (p.Kind)
        {
            case Kind.Window: windows.Place(p.Read<ViewInfo>()); break;
            case Kind.WindowIcon: if (session.WindowIcons && p.Data.Length <= 2 * StreamAppIcon.Bytes) windows.SetIcon(p.Read<WindowIcon>()); break;
            case Kind.WindowCaption: windows.UpdateCaption(p.Read<WindowCaption>()); break;
            case Kind.ResizeWindow: windows.ResizeSource(p.Read<WindowSize>()); break;
            case Kind.WindowResized: windows.Resized(p.Read<WindowSize>()); break;
            case Kind.WindowPlaced: windows.Ready(p.Read<Guid>()); break;
            case Kind.EndWindow: windows.End(p.Read<Guid>()); break;
            case Kind.ViewCommand: windows.ChangeView(p.Read<ViewCommand>()); break;
            case Kind.ViewVisibility: windows.SetViewVisible(p.Read<ViewVisibility>()); break;
            case Kind.HomePreview: windows.HomePreview(p.Read<ViewInfo>()); break;
            case Kind.ClearHomePreview: windows.ClearPreview(p.Read<Guid>()); break;
            case Kind.ReturnWindow:
                var r = p.Read<ReturnInfo>(); windows.Restore(r.Id,r.X == int.MinValue ? null : layout.FromWire(new(r.X,r.Y))); break;
            default: throw new InvalidDataException("Unexpected desktop message.");
        }
    }
    public void Dispose()
    {
        Input.Dispose(); Files.Dispose(); Windows.Dispose(); Clipboard.Dispose(); Performance.Dispose();
    }
}
