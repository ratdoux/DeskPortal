using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace DeskLink;

// Membership belongs to the UI thread. Each confirmed pair has separate input and video links.
sealed class ScreenPeers(Form owner, Guid device, Func<DeskSettings> settings, MonitorInput input,
    Action<string> status, Action changed, ConfirmedPairing.Confirm confirm) : IDisposable
{
    public const int Port = 47833;
    public DesktopAvailability? Availability { get; set; }
    public Action HistoryChanged { get; set; } = () => { };
    public Action<MonitorSession,Packet>? GroupMessage { get; set; }
    public Action? ProjectRequested { get; set; }
    public IClipboardAccess? SystemClipboard { get; init; }
    public string? ReceivedDirectory { get; init; }
    public Action<MouseSample>? RemotePointer { get; set; }
    public IEnumerable<ComputerSession> Desktops => Sessions.Select(s => s.Desktop).OfType<ComputerSession>();
    public MonitorSession? Session(IPAddress address) => connections.GetValueOrDefault(address)?.Screen;
    static readonly string path = Path.Combine(AppStorage.Root, "screen-peers.txt");
    sealed class Connection : IDisposable
    {
        public readonly CancellationTokenSource Stop = new();
        public Channel<TcpClient>? Links;
        public Peer? Peer;
        public MonitorSession? Screen;
        public bool Outgoing, Comparing;
        public NearbyComputer? Expected;
        public Sharing Remote;
        public void Dispose()
        {
            Stop.Cancel(); Screen?.Dispose(); Screen = null; Peer?.Dispose();
            Links?.Writer.TryComplete();
            while (Links?.Reader.TryRead(out var socket) == true) socket.Dispose();
        }
    }
    readonly Dictionary<IPAddress, Connection> connections = [];
    IPAddress[] allowed = [];
    TcpListener? listener;
    bool closed, configuring;
    public bool Configuring => configuring;
    public bool Ready(IPAddress address) => allowed.Contains(address) && listener != null;
    public IEnumerable<IPAddress> Addresses => allowed;
    public IEnumerable<MonitorSession> Sessions => connections.Values.Select(c => c.Screen).OfType<MonitorSession>();
    public bool Busy(IPAddress address) => connections.ContainsKey(address);
    public string? ConnectedName(IPAddress address) => connections.GetValueOrDefault(address)?.Screen?.Name;
    public string State(IPAddress address) => ConnectedName(address) ?? (Busy(address) ? "Pairing…" : "Ready to pair");

    public async Task Initialize()
    {
        // Import the previous single address once, including upgrades where the
        // user had already added one or more projection partners.
        string marker = Path.Combine(AppStorage.Root,"computers-migrated");
        var entries = (File.Exists(path) ? File.ReadAllLines(path) : []).Select(PeerFirewall.ParsePeer).ToList();
        bool migrate = !File.Exists(marker);
        if (migrate && PeerFirewall.LoadPeer() is { } previous && !entries.Contains(previous)) entries.Add(previous);
        if (entries.Any(e => e == null)) throw new InvalidDataException("Invalid saved screen peer address.");
        if (entries.Count != 0) await Configure(entries.OfType<IPAddress>().Distinct().ToArray(), migrate);
        if (migrate) { Directory.CreateDirectory(AppStorage.Root); File.WriteAllText(marker,"1"); }
    }
    public async Task Configure(IPAddress[] addresses, bool save = true)
    {
        if (closed || configuring) return;
        configuring = true; changed();
        try
        {
            await PeerFirewall.EnsureScreens(PeerFirewall.ApplicationPath(), addresses);
            if (closed) return;
            foreach (var ip in connections.Keys.Except(addresses).ToArray()) Disconnect(ip);
            allowed = addresses.ToArray();
            if (save)
            {
                Directory.CreateDirectory(AppStorage.Root);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.WriteAllLines(temp, allowed.Select(ip => ip.ToString())); File.Move(temp, path, true); }
                finally { File.Delete(temp); }
            }
            ListenOn(new(IPAddress.Any, Port), allowed);
        }
        finally { configuring = false; changed(); }
    }
    internal int ListenOn(IPEndPoint bind, IPAddress[] addresses)
    {
        allowed = addresses;
        if (allowed.Length == 0) { listener?.Stop(); listener = null; return 0; }
        if (listener == null)
        {
            var server = new TcpListener(bind);
            server.Start(); listener = server; _ = Listen(server);
        }
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    async Task Listen(TcpListener server)
    {
        try
        {
            while (server == listener)
            {
                var socket = await server.AcceptTcpClientAsync();
                var address = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address;
                if (closed || !allowed.Contains(address)) { socket.Dispose(); continue; }
                if (connections.TryGetValue(address, out var c))
                {
                    if (c.Outgoing && !c.Comparing && c.Peer == null &&
                        ((IPEndPoint)socket.Client.LocalEndPoint!).Address.GetAddressBytes().AsSpan().SequenceCompareTo(address.GetAddressBytes()) > 0)
                    {
                        // If both users dialled each other, keep the socket initiated by the lower address.
                        Disconnect(address);
                        _ = Connect(address,socket,c.Expected);
                    }
                    else if (c.Links?.Writer.TryWrite(socket) != true) socket.Dispose();
                }
                else _ = Connect(address, socket);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            if (server == listener && !closed) { listener = null; server.Stop(); status($"Screen pairing listener stopped. {ex.Message}"); changed(); }
        }
    }
    public async Task Connect(IPAddress address, TcpClient? incoming = null, NearbyComputer? expected = null)
    {
        if (closed || !Ready(address) || Busy(address)) { incoming?.Dispose(); return; }
        var c = new Connection { Outgoing = incoming == null, Expected = expected };
        connections.Add(address, c);
        var stop = c.Stop.Token;
        using var socket = incoming ?? new TcpClient(AddressFamily.InterNetwork);
        changed();
        try
        {
            if (incoming == null)
            {
                using var dial = CancellationTokenSource.CreateLinkedTokenSource(stop);
                dial.CancelAfter(TimeSpan.FromSeconds(6));
                var local = (IPEndPoint)listener!.LocalEndpoint;
                socket.Client.Bind(new IPEndPoint(local.Address, 0));
                await socket.ConnectAsync(address, local.Port, dial.Token);
            }
            else c.Links = Channel.CreateBounded<TcpClient>(2);
            string? verified = null;
            async Task<bool> Compare(string name, string code, CancellationToken token)
            {
                c.Comparing = true;
                bool accepted = await confirm(name, code, token);
                if (accepted) verified = name;
                return accepted;
            }
            var links = c.Links;
            using var peer = await ConfirmedPairing.Pair(socket, incoming == null, device, Environment.MachineName, expected,
                Compare, stop, links == null ? null : links.Reader.ReadAsync);
            c.Peer = peer;
            links?.Writer.TryComplete(); c.Links = null;
            while (links?.Reader.TryRead(out var unused) == true) unused.Dispose();
            stop.ThrowIfCancellationRequested();
            var bounds = SystemInformation.VirtualScreen;
            peer.Send(Kind.Hello, new DeskHello(2, Environment.MachineName, bounds.Width, bounds.Height, false,
                settings().Features, VideoCodec.VideoDecoderMask(), CaptionUpdates:true, LatencyProbe:true, ViewVisibility:true,
                Displays: DisplayInfo.Read(bounds), LayoutNode:device, MonitorProjection:true, WindowIcons:true, PointerOnly:true, FullSharing:true));
            using var controls = new ControlDispatchWindow();
            using var cancel = stop.Register(peer.Dispose);
            using var release = peer.Token.Register(() =>
            {
                void Release() => c.Screen?.Desktop?.Input.ReleaseReceived();
                if (controls.OnOwnerThread) Release(); else controls.Post(Release);
            });
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Task.Run(() => peer.Run(async packet =>
            {
                if (Peer.IsData(packet.Kind)) await ready.Task.WaitAsync(peer.Token).ConfigureAwait(false);
                if (packet.Kind == Kind.FileChunk && c.Screen?.Desktop is { } files) { files.Clipboard.FilePacket(packet); return; }
                if (c.Screen?.Desktop is { } current && packet.Kind is Kind.Mouse or Kind.WindowInput)
                {
                    var report = packet.Kind == Kind.Mouse ? new ControlMessage(Kind.Mouse,packet.Read<MouseSample>()) :
                        new ControlMessage(Kind.WindowInput,packet.Read<WindowEvent>());
                    async void Move(ControlMessage incoming)
                    {
                        if (stop.IsCancellationRequested || peer.Token.IsCancellationRequested) return;
                        try
                        {
                            if (incoming.Value is MouseSample sample)
                            { if (current.Active.HasFlag(Sharing.Mouse)) RemotePointer?.Invoke(sample); await current.Input.Receive(sample); }
                            else if (current.Active.HasFlag(Sharing.Windows)) await current.Windows.Input((WindowEvent)incoming.Value);
                        }
                        catch (Exception e) { status(e.Message); peer.Dispose(); }
                    }
                    if (report.IsMotion && controls.PostPointer(report,Move)) return;
                }
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async void Apply()
                {
                    try
                    {
                        if (stop.IsCancellationRequested || peer.Token.IsCancellationRequested) { done.TrySetCanceled(); return; }
                        if (packet.Kind == Kind.Hello && c.Screen == null)
                        {
                            var hello = packet.Read<DeskHello>();
                            if (!hello.MonitorProjection || hello.Name != verified || hello.Version != 2 ||
                                hello.Width is < 1 or > 65535 || hello.Height is < 1 or > 65535 ||
                                hello.FullSharing && (hello.LayoutNode != peer.ConfirmedDevice || Sessions.Any(s => s.Node == hello.LayoutNode)) ||
                                !DisplayInfo.Valid(hello.Displays, new(hello.Width, hello.Height)))
                                throw new InvalidDataException("The paired PC did not provide a valid monitor inventory.");
                            peer.VideoDecoders = hello.VideoDecoders; c.Remote = hello.Features;
                            c.Screen = new(peer, hello.Name, hello.Displays!, owner, input, status, changed, hello.PointerOnly, Availability);
                            c.Screen.Node = hello.LayoutNode;
                            if (hello.FullSharing)
                                c.Screen.Desktop = new(owner,peer,hello,settings(),status,HistoryChanged,Availability,SystemClipboard,ReceivedDirectory);
                            ApplySettings(c); changed(); ready.TrySetResult();
                        }
                        else if (c.Screen == null) throw new InvalidDataException("Expected monitor inventory.");
                        else if (packet.Kind == Kind.MonitorPolicy)
                        {
                            c.Remote = packet.Read<Sharing>(); ApplySettings(c); changed();
                        }
                        else if (c.Screen.Desktop is { } desktop && desktop.UpdatePolicy(packet)) { ApplySettings(c); changed(); }
                        else if (packet.Kind is Kind.IntroduceComputer or Kind.GroupLayout or Kind.RequestGroupLayout && c.Screen.Desktop != null) GroupMessage?.Invoke(c.Screen,packet);
                        else if (packet.Kind == Kind.MonitorPicker && c.Screen.Desktop?.Active.HasFlag(Sharing.Mouse) == true) ProjectRequested?.Invoke();
                        else if (MonitorSession.Handles(packet.Kind)) await c.Screen.Receive(packet, controls);
                        else if (c.Screen.Desktop != null)
                        {
                            if (packet.Kind == Kind.Mouse && c.Screen.Desktop.Active.HasFlag(Sharing.Mouse)) RemotePointer?.Invoke(packet.Read<MouseSample>());
                            await c.Screen.Desktop.Receive(packet,controls);
                        }
                        else throw new InvalidDataException("Update DeskPortal on both computers for desktop sharing.");
                        done.TrySetResult();
                    }
                    catch (Exception ex) { done.TrySetException(ex); }
                }
                if (Peer.IsData(packet.Kind)) owner.BeginInvoke((Action)Apply);
                else controls.Post(Apply);
                await done.Task.WaitAsync(peer.Token).ConfigureAwait(false);
            }), stop);
        }
        catch (Exception ex) { if (!closed && !stop.IsCancellationRequested) status($"Screen peer {address} disconnected. {ex.Message}"); }
        finally
        {
            if (connections.GetValueOrDefault(address) == c) connections.Remove(address);
            c.Dispose(); c.Stop.Dispose(); if (!closed) changed();
        }
    }
    void ApplySettings(Connection c)
    {
        var current = settings(); c.Screen?.Desktop?.Configure(current);
        c.Screen?.Configure(c.Screen.Desktop?.Active ?? (current.Features & c.Remote),current.Stream);
    }
    public void SettingsChanged()
    {
        foreach (var c in connections.Values)
        {
            if (c.Peer == null) continue;
            ApplySettings(c); if (c.Screen?.Desktop == null) c.Peer.Send(Kind.MonitorPolicy, settings().Features);
        }
        changed();
    }
    public void Disconnect(IPAddress address)
    {
        if (connections.Remove(address, out var c)) c.Dispose();
        changed();
    }
    public void DisconnectAll()
    {
        foreach (var ip in connections.Keys.ToArray()) Disconnect(ip);
    }
    public void Dispose() { closed = true; listener?.Stop(); listener = null; DisconnectAll(); }
}
