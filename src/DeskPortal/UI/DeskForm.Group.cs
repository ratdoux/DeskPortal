using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DeskLink;

sealed record ComputerIntroduction(string Address,string Name,Guid Node);
sealed record ComputerTile(Guid Computer,string Display,int X,int Y);
sealed record ComputerLayout(long Version,Guid Author,ComputerTile[] Tiles);

sealed partial class DeskForm
{
    readonly HashSet<(Guid,Guid)> introduced = [];
    readonly Dictionary<IPAddress,(MonitorSession Sponsor,NearbyComputer Computer)> invitations = [];
    readonly SemaphoreSlim networkSetup = new(1,1);
    long layoutVersion;
    Guid layoutAuthor;

    async Task DiscoverGroup()
    {
        var stop = formLifetime.Token;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var discovery = new NearbyComputers(deviceId,Environment.MachineName,() => screenPeers.Addresses);
                nearby = discovery;
                discovery.Changed += () => { RefreshComputers(); CheckInvitations(); };
                await discovery.Run(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (SocketException e) { Status($"Discovery will retry. {e.Message}"); }
            finally { nearby = null; RefreshComputers(); }
            try { await Task.Delay(2000,stop); } catch (OperationCanceledException) { return; }
        }
    }
    void UpdateGroupControls()
    {
        var members = screenPeers.Sessions.Where(s => s.Desktop != null).ToArray();
        foreach (var member in members)
        {
            var c = member.Desktop!;
            c.Clipboard.Timeline = groupClipboard;
            c.Clipboard.SupersedeCopies = () => { foreach (var target in ClipboardPeers) target.Clipboard.CancelAutomatic(); };
            c.Clipboard.PublishClip = clip => { foreach (var target in ClipboardPeers) target.Peer.Send(Kind.Clip,clip); };
            c.Clipboard.PublishCopiedFiles = (paths,clip,auto) =>
            {
                foreach (var target in ClipboardPeers.Where(t => t.Active.HasFlag(Sharing.Files)))
                    target.Clipboard.SendFiles(paths,fromClipboard:true,automatic:auto,copy:clip);
            };
        }
        bool clips = ClipboardPeers.Any();
        if (clips && !listeningClipboard)
        {
            sequence = Win.GetClipboardSequenceNumber(); listeningClipboard = Win.AddClipboardFormatListener(Handle);
        }
        else if (!clips && listeningClipboard) { Win.RemoveClipboardFormatListener(Handle); listeningClipboard = false; observe.Stop(); }
        history.Enabled = clips; RefreshHistory();
        use.Enabled = clips && history.SelectedItem != null;
        side.Visible = false; performanceTimer.Enabled = members.Length != 0;
        SetInputThreadPriority(members.Any(s => (s.Desktop!.Active & (Sharing.Mouse | Sharing.Windows)) != 0));
        var features = SelectedComputer?.Active ?? members.Aggregate(Sharing.None,(f,s) => f | s.Desktop!.Active);
        sharingState.Visible = members.Length != 0; sharingState.Text = $"Sharing · {features:G}";
        UpdateComputerSelection(); Introduce(members,introduced);
    }
    internal static void Introduce(MonitorSession[] members,HashSet<(Guid,Guid)> introduced)
    {
        var present = members.Select(m => m.Node).ToHashSet();
        introduced.RemoveWhere(p => !present.Contains(p.Item1) || !present.Contains(p.Item2));
        foreach (var a in members)
            foreach (var b in members)
                if (a.Node.CompareTo(b.Node) < 0 && introduced.Add((a.Node,b.Node)))
                {
                    a.Desktop!.Peer.Send(Kind.IntroduceComputer,new ComputerIntroduction(b.Address!.ToString(),b.Name,b.Node));
                    b.Desktop!.Peer.Send(Kind.IntroduceComputer,new ComputerIntroduction(a.Address!.ToString(),a.Name,a.Node));
                }
    }
    void GroupMessage(MonitorSession sponsor,Packet packet)
    {
        if (packet.Kind == Kind.RequestGroupLayout)
        {
            if (layoutVersion > 0 && pointerLayout is { Group:true } current)
                sponsor.Desktop!.Peer.Send(Kind.GroupLayout,new ComputerLayout(layoutVersion,layoutAuthor,GroupTiles(current)));
            return;
        }
        if (packet.Kind == Kind.GroupLayout) { ApplyGroupLayout(packet.Read<ComputerLayout>()); return; }
        var invite = packet.Read<ComputerIntroduction>();
        if (PeerFirewall.ParsePeer(invite.Address) is not { } ip || !NearbyComputers.ValidName(invite.Name) ||
            invite.Node == Guid.Empty || invite.Node == deviceId || invite.Node == sponsor.Node ||
            Equals(ip,sponsor.Address) || LocalIPv4.Read(null).Contains(ip) || !OnLocalNetwork(ip) ||
            screenPeers.Busy(ip) || invitations.ContainsKey(ip) || invitations.Count >= 16) return;
        invitations.Add(ip,(sponsor,new(invite.Node,invite.Name,ip)));
        _ = AllowIntroduction(ip,sponsor);
    }
    static bool OnLocalNetwork(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Any(a =>
            {
                var local = a.Address.GetAddressBytes(); var mask = a.IPv4Mask.GetAddressBytes();
                return a.PrefixLength > 0 && Enumerable.Range(0,4).All(i => (bytes[i] & mask[i]) == (local[i] & mask[i]));
            });
    }
    async Task AllowIntroduction(IPAddress ip,MonitorSession sponsor)
    {
        await networkSetup.WaitAsync();
        try
        {
            if (closing || !screenPeers.Sessions.Contains(sponsor)) { invitations.Remove(ip); return; }
            if (!screenPeers.Addresses.Contains(ip))
            {
                if (screenPeers.Configuring || screenPeers.Addresses.Count() >= 16) { invitations.Remove(ip); return; }
                Status($"{sponsor.Name} introduced {invitations[ip].Computer.Name}. Setting up peer-only network access.");
                await screenPeers.Configure(screenPeers.Addresses.Append(ip).ToArray());
            }
            CheckInvitations();
        }
        catch (Exception e) { invitations.Remove(ip); Status($"Could not allow {ip}. {e.Message}"); }
        finally { networkSetup.Release(); }
    }
    void CheckInvitations()
    {
        foreach (var (ip,invite) in invitations.ToArray())
        {
            if (!screenPeers.Sessions.Contains(invite.Sponsor) || screenPeers.Busy(ip)) { invitations.Remove(ip); continue; }
            if (deviceId.CompareTo(invite.Computer.Id) >= 0 || !screenPeers.Ready(ip) ||
                nearby?.Computers.Contains(invite.Computer) != true) continue;
            invitations.Remove(ip);
            _ = screenPeers.Connect(ip,expected:invite.Computer);
        }
    }
    ComputerTile[] GroupTiles(ScreenPointerLayout group) => group.Map.Tiles.Select(t =>
    {
        var other = group.Target(t);
        return new ComputerTile(other?.Session.Node ?? deviceId,other?.Monitor.Id ?? t.Display.Id,t.Desk.X,t.Desk.Y);
    }).ToArray();
    void SendGroupLayout(ScreenPointerLayout group)
    {
        layoutVersion++; layoutAuthor = deviceId;
        var change = new ComputerLayout(layoutVersion,deviceId,GroupTiles(group));
        foreach (var c in group.Computers) c.Peer.Send(Kind.GroupLayout,change);
    }
    void ApplyGroupLayout(ComputerLayout change)
    {
        if (pointerLayout is not { Group:true } group || change.Author == Guid.Empty || change.Version is < 1 or > 9007199254740991 ||
            change.Version < layoutVersion || change.Version == layoutVersion && change.Author.CompareTo(layoutAuthor) <= 0 ||
            change.Tiles?.Length != group.Map.Tiles.Length) return;
        var current = GroupTiles(group);
        var received = change.Tiles.Where(t => t != null).ToLookup(t => (t.Computer,t.Display));
        if (current.Any(t => received[(t.Computer,t.Display)].Count() != 1)) return;
        var positions = current.Select((t,i) =>
        {
            var p = received[(t.Computer,t.Display)].First();
            return new TilePosition(group.Map.Tiles[i].Display.Id,p.X,p.Y);
        }).ToArray();
        var plan = new ScreenPlan(positions[..group.Map.Here.Length],positions[group.Map.Here.Length..])
            { GroupVersion = change.Version, GroupAuthor = change.Author };
        if (group.Map.Validate(plan,out _) != null) return;
        screenPointer?.Reclaim();
        foreach (var c in group.Computers) { c.Windows.CancelDrag(); c.Files.CancelSharing(); }
        group.Map.Apply(plan); group.UpdateComputers();
        layoutVersion = change.Version; layoutAuthor = change.Author;
        arrangement.SetLayout(group.Map,group.Labels);
        try { plan.Save(group.StorageKey); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status(e.Message); }
    }
}
