namespace DeskLink;

// Qualify native display IDs by their owning computer in the shared coordinate space.
sealed class ScreenPointerLayout
{
    readonly Dictionary<string, MonitorChoice> targets;
    readonly DeskLayout? primary;
    public DeskLayout Map { get; }
    public string StorageKey { get; }
    public Dictionary<string,string> Labels { get; }
    public ScreenPlan? PrimaryPlan { get; }
    public MonitorChoice[] Extras { get; }
    public ComputerSession[] Computers { get; }
    public bool Group => primary == null && Computers.Length != 0;
    public ScreenPointerLayout(DesktopTopology local, DeskLayout? primary, string? primaryName, MonitorChoice[] extras, bool load)
    {
        this.primary = primary;
        PrimaryPlan = primary?.Plan;
        Extras = extras;
        Computers = extras.Select(m => m.Session.Desktop).OfType<ComputerSession>().Distinct().ToArray();
        static string Id(MonitorChoice m) => $"{m.Session.Address}/{m.Monitor.Id}";
        targets = extras.ToDictionary(Id);
        Labels = extras.ToDictionary(Id, m => $"{m.Session.Name} · {m.Number}");
        StorageKey = "pointer layout/" + primaryName + "/" + string.Join("|", targets.Keys.Order(StringComparer.Ordinal));
        var here = primary?.Here ?? local.Displays;
        var there = (primary?.There ?? []).Concat(extras.Select(m => m.Monitor with { Id = Id(m) })).ToArray();
        Map = new(local.Bounds, Size.Empty, primary?.Right ?? true, here, there);
        var home = primary?.Plan.Here ?? here.Select(d => new TilePosition(d.Id,d.Bounds.X,d.Bounds.Y)).ToArray();
        var remote = new List<TilePosition>(primary?.Plan.There ?? []);
        // Extend the existing arrangement from a real outer edge, including irregular desktops.
        var boxes = primary?.Tiles.Select(t => t.Desk).ToArray() ?? here.Select(d => d.Bounds).ToArray();
        var edge = boxes.MinBy(b => b.Left);
        foreach (var m in extras)
        {
            edge = new Rectangle(edge.Left - m.Monitor.Bounds.Width, edge.Top, m.Monitor.Bounds.Width, m.Monitor.Bounds.Height);
            remote.Add(new(Id(m), edge.X, edge.Y));
        }
        var start = new ScreenPlan(home, remote.ToArray());
        if (Map.Validate(start, out _) == null) Map.Apply(start);
        if (Group)
        {
            var own = Computers[0].Peer.LocalAddress!.ToString();
            var ordered = extras.Select(m => (Address:m.Session.Address!.ToString(), Info:m.Monitor, Key:Id(m), Here:false))
                .Concat(here.Select(d => (Address:own,Info:d,Key:d.Id,Here:true)))
                .GroupBy(m => m.Address).OrderBy(g => g.Key,StringComparer.Ordinal);
            Point? contact = null;
            List<TilePosition> homeTiles = [], otherTiles = [];
            foreach (var machine in ordered)
            {
                var displays = machine.OrderBy(d => d.Key,StringComparer.Ordinal).ToArray();
                var left = displays.MinBy(d => d.Info.Bounds.Left).Info.Bounds;
                var right = displays.MaxBy(d => d.Info.Bounds.Right).Info.Bounds;
                int dx = (contact?.X ?? 0)-left.Left, dy = contact.HasValue ? contact.Value.Y-left.Top : 0;
                foreach (var d in displays) (d.Here ? homeTiles : otherTiles).Add(new(d.Key,dx+d.Info.Bounds.X,dy+d.Info.Bounds.Y));
                contact = new(right.Right+dx,right.Top+dy);
            }
            var canonical = new ScreenPlan(homeTiles.ToArray(),otherTiles.ToArray());
            if (Map.Validate(canonical,out _) != null)
            {
                int x = 0; homeTiles.Clear(); otherTiles.Clear();
                foreach (var machine in ordered)
                    foreach (var d in machine.OrderBy(d => d.Info.Bounds.X).ThenBy(d => d.Info.Bounds.Y).ThenBy(d => d.Key,StringComparer.Ordinal))
                    {
                        (d.Here ? homeTiles : otherTiles).Add(new(d.Key,x,0)); x += d.Info.Bounds.Width;
                    }
                canonical = new(homeTiles.ToArray(),otherTiles.ToArray());
            }
            Map.Apply(canonical);
        }
        var saved = load ? ScreenPlan.Load(StorageKey) : null;
        if (saved == null && load && Group && PeerFirewall.LoadPeer() is { } oldAddress &&
            extras.FirstOrDefault(m => Equals(m.Session.Address,oldAddress))?.Session is { } previous)
        {
            var remaining = extras.Where(m => m.Session != previous).ToArray();
            var oldKey = "pointer layout/" + previous.Name + "/" + string.Join("|",remaining.Select(Id).Order(StringComparer.Ordinal));
            var old = ScreenPlan.Load(oldKey) ?? ScreenPlan.Load(previous.Name);
            if (old?.Here != null && old.There != null && old.Here.All(t => t != null) && old.There.All(t => t != null))
            {
                var remoteTiles = old.There.Select(t => targets.ContainsKey(t.Id) ? t : t with { Id = oldAddress + "/" + t.Id }).ToList();
                var candidate = new ScreenPlan(old.Here,remoteTiles.ToArray());
                var outer = old.Here.Concat(remoteTiles).MinBy(t => t.X);
                foreach (var m in remaining.Where(m => remoteTiles.All(t => t.Id != Id(m)) && outer != null))
                {
                    outer = new TilePosition(Id(m),outer!.X-m.Monitor.Bounds.Width,outer.Y);
                    remoteTiles.Add(outer);
                }
                saved = candidate with { There = remoteTiles.ToArray(), GroupVersion = remaining.Length != 0 && old.There.Any(t => targets.ContainsKey(t.Id)) ? 2 : 1 };
            }
        }
        if (saved != null && Map.Validate(saved, out _) == null)
        {
            // A main peer can change its shared layout while an additional PC is offline.
            // Keep those current positions whenever the saved main subset is a standalone pair.
            if (primary != null && primary.Validate(ForPrimary(saved),out _) == null)
                saved = new(primary.Plan.Here, [..primary.Plan.There, ..saved.There.Where(p => targets.ContainsKey(p.Id))]);
            if (Map.Validate(saved,out _) == null) Map.Apply(saved);
        }
        UpdateComputers();
    }
    public void UpdateComputers()
    {
        foreach (var session in Computers)
        {
            var tiles = Map.Tiles.Where(t => t.Here || Target(t)?.Session.Desktop == session)
                .Select(t => t.Here ? t : t with { Display = Target(t)!.Monitor }).ToArray();
            session.Layout.ApplyGroupTiles(tiles);
        }
    }
    public ComputerSession? NearestComputer(Point p)
    {
        long best = long.MaxValue;
        ComputerSession? result = null;
        foreach (var tile in Map.Tiles)
        {
            if (Target(tile)?.Session.Desktop is not { } computer) continue;
            var near = Map.Clamp(tile.Desk,p);
            long x = near.X-p.X,y=near.Y-p.Y, distance=x*x+y*y;
            if (distance < best) { best=distance; result=computer; }
        }
        return result;
    }
    public MonitorChoice? Target(DisplayTile? tile) => tile is { Here: false } ? targets.GetValueOrDefault(tile.Display.Id) : null;
    public Point PrimaryPoint(DisplayTile tile, Point point)
    {
        if (primary == null) return point;
        var original = primary.Tiles.First(t => t.Here == tile.Here && t.Display.Id == tile.Display.Id);
        return original.ToDesk(tile.ToNative(point));
    }
    public ScreenPlan ForPrimary(ScreenPlan plan) => new(plan.Here, plan.There.Where(p => !targets.ContainsKey(p.Id)).ToArray());
}
