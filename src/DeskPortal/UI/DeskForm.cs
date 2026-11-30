using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace DeskLink;

sealed record ComputerRow(IPAddress Address, string Name, string Status, NearbyComputer? Nearby = null, bool ScreenPeer = false)
{
    public override string ToString() => $"{Name} ({Address}) · {Status}";

    public static ComputerRow[] List(IEnumerable<NearbyComputer> nearby, IPAddress? mainAddress, string? mainName, ScreenPeers screens)
    {
        var rows = new Dictionary<IPAddress, ComputerRow>();
        foreach (var pc in nearby)
            rows[pc.Address] = new(pc.Address, pc.Name, "Available", pc);
        if (mainAddress != null && mainName != null)
            rows[mainAddress] = new(mainAddress, mainName, "Connected");
        foreach (var ip in screens.Addresses)
        {
            var name = screens.ConnectedName(ip);
            string status = name != null ? "Connected" : screens.Busy(ip) ? "Connecting…" : "Saved";
            if (rows.TryGetValue(ip, out var row))
                rows[ip] = row with { Name = name ?? row.Name, Status = status == "Saved" ? row.Status : status, ScreenPeer = true };
            else rows[ip] = new(ip, name ?? ip.ToString(), status, ScreenPeer: true);
        }
        return rows.Values.OrderByDescending(r => r.Address.Equals(mainAddress) || r.Nearby != null)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Address.ToString()).ToArray();
    }
}

sealed partial class DeskForm : Form
{
    readonly DeskList computers = new() { AccessibleName = "Nearby computers" };
    readonly Guid deviceId = Guid.NewGuid();
    readonly CancellationTokenSource formLifetime = new();
    readonly BlockButton networkAccess = new() { Text = "Network access" };
    readonly Label machine = DeskStyle.Caption($"This PC  ·  {Environment.MachineName}\nIPv4  ·  Checking…");
    readonly Panel dashboard = new() { Dock = DockStyle.Fill, AutoScroll = true };
    int addressRevision;
    QuickStartForm? guide;
    NearbyComputers? nearby;
    readonly ComboBox side = new() { AccessibleName = "Other screen position", DropDownStyle = ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat, Width = 120 };
    readonly BlockButton connect = new() { Text = "Connect", Enabled = false },
        disconnect = new() { Text = "Disconnect", Enabled = false }, restore = new() { Text = "Bring windows home", Enabled = false },
        files = new() { Text = "Send files…", Enabled = false }, use = new() { Text = "Use selected item", Enabled = false };
    readonly Label state = new() { Text = "Disconnected", AutoSize = true, Font = new Font("Segoe UI", 11, FontStyle.Bold) };
    readonly Label detail = new() { Text = "Open DeskPortal on the other PC to find it here.", AutoSize = true, MaximumSize = new Size(565, 0) };
    readonly Label sharingState = new() { AutoSize = true, Visible = false };
    readonly Label streamState = new() { AutoSize = true, Visible = false, MaximumSize = new Size(620, 0) };
    DeskSettings settings;
    Sharing remoteFeatures, acknowledged, active;
    const Sharing TransferFeatures = Sharing.Files | Sharing.Clipboard;
    long preferenceRevision;
    readonly DeskList history = new() { AccessibleName = "Shared clipboard history" };
    readonly Label noComputers = new EmptyListLabel(false) { Text = "No computers found yet.", Tag = Tone.Quiet };
    readonly Label noHistory = new EmptyListLabel(true) { Text = "Clipboard history appears after pairing.", Tag = Tone.Quiet };
    readonly Label historyShortcut = DeskStyle.Caption("");
    readonly Label shortcutWarning = DeskStyle.Caption("");
    readonly ScreenArrangement arrangement = new();
    readonly DesktopAvailability desktop = new();
    readonly System.Windows.Forms.Timer displaySettle = new() { Interval = 1500 };
    DesktopTopology topology = DesktopTopology.Read();
    DesktopTopology? pendingTopology;
    readonly BlockButton editLayout = new() { Text = "Edit screen layout", Visible = false };
    string? pairedName;
    DeskHello? localHello;
    long layoutRevision;
    bool layoutLeader, lastLayoutFromLeader;
    readonly SessionHotkeys hotkeys = new();
    readonly MonitorInput monitorInput = new();
    readonly ScreenPeers screenPeers;
    readonly ClipboardTimeline groupClipboard = new();
    ComputerSession? SelectedComputer => computers.SelectedItem is ComputerRow row ? screenPeers.Session(row.Address)?.Desktop : null;
    ComputerSession? FileRecipient => computers.SelectedItem is ComputerRow ? SelectedComputer : screenPeers.Desktops.Count() == 1 ? screenPeers.Desktops.First() : null;
    IEnumerable<ComputerSession> ClipboardPeers => screenPeers.Desktops.Where(c => c.Active.HasFlag(Sharing.Clipboard));
    MonitorSession? primaryScreen;
    MonitorPicker? picker;
    ScreenPeerDialog? peerDialog;
    readonly BlockButton project = new() { Text = "Project screen", Enabled = false };
    readonly BlockButton stopScreens = new() { Text = "Stop projecting", Visible = false };
    readonly Label screenStatus = new() { AutoSize = true, Visible = false };
    readonly BlockButton preferences = new() { Text = "Settings" }, stats = new() { Text = "Performance" };
    // The transfer connection's reader thread also reads these three. See WriteChunk.
    volatile Peer? peer;
    volatile SharedClipboard? clipboard;
    volatile bool closing;
    DeskLayout? layout;
    WindowDesk? windows;
    PointerBridge? pointer;
    PointerBridge? screenPointer;
    ScreenPointerLayout? pointerLayout;
    InputThreadPriority? inputThreadPriority;
    EdgeFiles? edgeFiles;
    bool listeningClipboard;
    uint sequence;
    readonly System.Windows.Forms.Timer observe = new() { Interval = 90 };
    readonly System.Windows.Forms.Timer performanceTimer = new() { Interval = 1000 };
    SessionPerformance? performance;
    PerformanceForm? performanceForm;
    int clipboardRetries;
    readonly bool listenToDesktop;
    public DeskForm() : this(true) { }
    internal DeskForm(bool listenToDesktop)
    {
        SuspendLayout();
        this.listenToDesktop = listenToDesktop;
        try { settings = DeskSettings.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            settings = new() { Features = Sharing.None };
            Shown += (_, _) => MessageBox.Show(this, $"Sharing is off because DeskPortal could not read your settings. Open Settings to choose what to share.\n\n{ex.Message}", "DeskPortal settings");
        }
        Text = "DeskPortal";
        screenPeers = new(this, deviceId, () => settings, monitorInput, Status, ScreensChanged, async (name, code, token) =>
        {
            using var prompt = new PairingDialog(name, code);
            return await prompt.Ask(peerDialog is { Visible: true } ? peerDialog : this, token);
        });
        screenPeers.Availability = listenToDesktop ? desktop : null;
        screenPeers.HistoryChanged = RefreshHistory;
        screenPeers.ProjectRequested = ProjectScreen;
        screenPeers.RemotePointer = sample => { if (sample.OutsideDesk == null) screenPointer?.BringPointerBack(); };
        screenPeers.GroupMessage = GroupMessage;
        Font = new Font("Segoe UI", 10);
        AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(822, 540);
        StartPosition = FormStartPosition.CenterScreen;
        side.Items.AddRange(["On the right", "On the left"]); side.SelectedIndex = 0;
        BuildDashboard();
        editLayout.Click += (_,_) => EditLayout();
        DeskStyle.Apply(this, settings.Appearance);
        UpdateShortcutHint();
        preferences.Click += (_, _) =>
        {
            using var dialog = new SettingsDialog(settings, SelectedComputer?.Remote ?? PeerFeatures, bindings => hotkeys.CheckAvailable(Handle, bindings));
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var selected = dialog.Selection;
            try { selected.Save(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { MessageBox.Show(this, ex.Message, "Could not save settings"); return; }
            UseSettings(selected);
        };
        stats.Click += (_, _) =>
        {
            if (performanceForm != null) { performanceForm.Activate(); return; }
            performanceForm = new PerformanceForm(settings.Appearance);
            performanceForm.FormClosed += (_, _) => performanceForm = null;
            performanceForm.Render(SelectedComputer?.Performance ?? performance);
            performanceForm.Show(this);
        };
        performanceTimer.Tick += (_, _) =>
        {
            var current = SelectedComputer?.Performance ?? performance ?? screenPeers.Desktops.FirstOrDefault()?.Performance;
            if (current == null) return;
            var sample = current.Sample();
            var sending = sample.Windows.Where(w => w.Sending).ToArray();
            streamState.Visible = sending.Length > 0;
            if (sending.Length > 0)
                streamState.Text = $"Sending · {string.Join(" / ", sending.Select(w => w.Codec).Distinct())} · {sending.Sum(w => w.Mbps):F1} Mbps actual (total)";
            performanceForm?.Render(current);
        };
        void ChooseComputer()
        {
            if (computers.SelectedItem is not ComputerRow row) return;
            if (screenPeers.Ready(row.Address) && !screenPeers.Busy(row.Address))
                _ = screenPeers.Connect(row.Address,expected:row.Nearby);
        }
        connect.Click += (_, _) => ChooseComputer();
        computers.SelectedIndexChanged += (_, _) => UpdateComputerSelection();
        computers.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left && computers.IndexFromPoint(e.Location) >= 0) ChooseComputer(); };
        computers.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ChooseComputer(); } };
        Shown += async (_, _) =>
        {
            await RefreshLocalAddress();
            if (listenToDesktop && !closing)
            {
                try { await screenPeers.Initialize(); }
                catch (Exception ex) { Status($"Could not set up computer access. {ex.Message}"); }
                if (!closing) { _ = DiscoverGroup(); if (!screenPeers.Addresses.Any()) ManageScreenPeers(); }
            }
        };
        networkAccess.Click += (_, _) => ManageScreenPeers();
        disconnect.Click += (_, _) =>
        {
            if (computers.SelectedItem is ComputerRow row && screenPeers.Busy(row.Address)) screenPeers.Disconnect(row.Address);
            else if (peer != null) Detach("Disconnected");
        };
        restore.Click += (_, _) => RecoverAll();
        files.Click += (_, _) =>
        {
            var recipient = FileRecipient?.Clipboard ?? clipboard;
            if (recipient == null) return;
            using var dialog = new OpenFileDialog { Multiselect = true, Title = $"Send files to {(computers.SelectedItem as ComputerRow)?.Name ?? pairedName}" };
            if (dialog.ShowDialog(this) == DialogResult.OK) recipient.SendFiles(dialog.FileNames);
        };
        void UseSelected() { if (history.SelectedItem is HistoryItem item) (ClipboardPeers.FirstOrDefault(c => item.Paths == null || c.Active.HasFlag(Sharing.Files))?.Clipboard ?? clipboard)?.Select(item); }
        use.Click += (_, _) => UseSelected();
        history.SelectedIndexChanged += (_, _) => use.Enabled = (ClipboardPeers.Any() || active.HasFlag(Sharing.Clipboard)) && history.SelectedItem != null;
        history.DoubleClick += (_, _) => UseSelected();
        history.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; UseSelected(); } };
        AllowDrop = true;
        DragEnter += (_, e) => e.Effect = (FileRecipient?.Active.HasFlag(Sharing.Files) == true || active.HasFlag(Sharing.Files)) && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) (FileRecipient?.Clipboard ?? clipboard)?.SendFiles(paths); };
        observe.Tick += (_, _) =>
        {
            observe.Stop();
            try { (ClipboardPeers.OrderByDescending(c => c.Active.HasFlag(Sharing.Files)).FirstOrDefault()?.Clipboard ?? clipboard)?.Observe(); }
            catch (ExternalException) { if (++clipboardRetries <= 4) observe.Start(); }
            catch (Exception ex) { Status(ex.Message); }
        };
        FormClosing += (_, _) => { closing = true; desktop.SetInputSharing(false); picker?.Close(); formLifetime.Cancel(); screenPointer?.Dispose(); Detach("Closed"); screenPeers.Dispose(); monitorInput.Dispose(); };
        displaySettle.Tick += (_, _) => CheckTopology();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
        FormClosed += (_, _) => { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged; displaySettle.Dispose(); observe.Dispose(); performanceTimer.Dispose(); };
        ResumeLayout(true);
    }
    void BuildDashboard()
    {
        var root = DeskStyle.Column(Tone.Canvas);
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var banner = new DeskBanner { AutoSize = true, Dock = DockStyle.Fill, Tag = Tone.Primary,
            ColumnCount = 3, Margin = Padding.Empty, Padding = new Padding(20, 12, 17, 12) };
        banner.ColumnStyles.Add(new(SizeType.AutoSize)); banner.ColumnStyles.Add(new(SizeType.Percent, 100));
        banner.ColumnStyles.Add(new(SizeType.AutoSize));
        var mark = new DeskMark { Anchor = AnchorStyles.Left };
        banner.Controls.Add(mark, 0, 0);
        var brand = DeskStyle.Heading("DeskPortal", 34); brand.Margin = Padding.Empty;
        banner.Controls.Add(brand, 1, 0);
        machine.Tag = Tone.Inverse; machine.Padding = new Padding(8, 5, 8, 5); machine.Anchor = AnchorStyles.Right;
        machine.Font = new Font("Consolas", 10, FontStyle.Bold);
        banner.Controls.Add(machine, 2, 0); DeskStyle.Row(root, banner);

        var body = DeskStyle.Column(Tone.Canvas, 16); DeskStyle.Row(root, body, true);
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var session = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        session.ColumnStyles.Add(new(SizeType.Percent, 100)); session.ColumnStyles.Add(new(SizeType.AutoSize));
        state.Font = new Font("Segoe UI", 14, FontStyle.Bold);
        state.Anchor = AnchorStyles.Left; state.Margin = Padding.Empty;
        session.Controls.Add(state, 0, 0);
        foreach (var b in new[] { preferences, stats, disconnect, files, restore, use, connect, editLayout, networkAccess }) DeskStyle.Button(b, b == connect);
        disconnect.Visible = false;
        var help = new BlockButton { Text = "Quick start" }; DeskStyle.Button(help);
        help.Click += (_, _) =>
        {
            if (guide != null) { guide.Activate(); return; }
            guide = new QuickStartForm(settings);
            guide.FormClosed += (_, _) => guide = null;
            guide.Show(this);
        };
        var tools = DeskStyle.LineOf(help, stats, preferences); tools.WrapContents = false;
        session.Controls.Add(tools, 1, 0);
        DeskStyle.Row(body, session);
        detail.Tag = Tone.Quiet; detail.Dock = DockStyle.Top; detail.MaximumSize = Size.Empty;
        detail.Margin = new Padding(0, 2, 0, 10); DeskStyle.Row(body, detail);

        var cards = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        cards.ColumnStyles.Add(new(SizeType.Percent, 50)); cards.ColumnStyles.Add(new(SizeType.Percent, 50));
        cards.RowStyles.Add(new(SizeType.Percent, 100)); DeskStyle.Row(body, cards, true);
        var devices = DeskStyle.Column(Tone.Frame, 14); devices.Margin = new Padding(0, 0, 6, 0);
        var clips = DeskStyle.Column(Tone.Frame, 14); clips.Margin = new Padding(6, 0, 0, 0);
        devices.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        clips.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        cards.Controls.Add(devices, 0, 0); cards.Controls.Add(clips, 1, 0);
        DeskStyle.Row(devices, DeskStyle.Heading("Nearby computers")); DeskStyle.Row(devices, ListArea(computers, noComputers), true);
        DeskStyle.Row(devices, DeskStyle.Caption("Screen layout"));
        DeskStyle.Row(devices, arrangement); side.SelectedIndexChanged += (_, _) => arrangement.SetSide(side.SelectedIndex == 0);
        DeskStyle.Row(devices, DeskStyle.LineOf(side, connect, editLayout));
        networkAccess.Text = "Manage computers";
        DeskStyle.Button(project);
        project.Click += (_, _) => ProjectScreen();
        DeskStyle.Row(devices, DeskStyle.LineOf(project));
        var clipHeading = DeskStyle.Heading("Clipboard history");
        clipHeading.Tag = Tone.Complement; clipHeading.Padding = new Padding(6, 2, 6, 2);
        DeskStyle.Row(clips, clipHeading); DeskStyle.Row(clips, ListArea(history, noHistory), true);
        DeskStyle.Row(clips, historyShortcut); DeskStyle.Row(clips, DeskStyle.LineOf(use));

        var toolbar = DeskStyle.LineOf(files, restore, disconnect, networkAccess); toolbar.Padding = new Padding(0, 10, 0, 0);
        DeskStyle.Row(body, toolbar);
        sharingState.Tag = streamState.Tag = Tone.Quiet;
        DeskStyle.Row(body, sharingState); DeskStyle.Row(body, streamState);
        DeskStyle.Button(stopScreens);
        stopScreens.Click += (_, _) => { foreach (var s in ScreenSessions().ToArray()) s.StopSending(); };
        DeskStyle.Row(body, DeskStyle.LineOf(screenStatus, stopScreens));
        shortcutWarning.Visible = false; shortcutWarning.MaximumSize = new Size(600, 0); DeskStyle.Row(body, shortcutWarning);
        dashboard.Controls.Add(root); Controls.Add(dashboard);
    }
    protected override void OnLoad(EventArgs e)
    {
        FitDashboard(); base.OnLoad(e);
    }
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (IsHandleCreated && !closing) BeginInvoke(FitDashboard);
    }
    void FitDashboard()
    {
        if (closing || WindowState != FormWindowState.Normal) return;
        var work = Screen.FromControl(this).WorkingArea;
        var canvas = LogicalToDeviceUnits(new Size(650, 475));
        dashboard.AutoScrollMinSize = canvas;
        var minimum = SizeFromClientSize(canvas);
        MinimumSize = new Size(Math.Min(minimum.Width, work.Width), Math.Min(minimum.Height, work.Height));
        var size = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
        Bounds = new Rectangle(Math.Clamp(Left, work.Left, work.Right - size.Width),
            Math.Clamp(Top, work.Top, work.Bottom - size.Height), size.Width, size.Height);
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (listenToDesktop) desktop.Register(Handle);
        NetworkChange.NetworkAddressChanged += NetworkChanged;
    }
    protected override void OnHandleDestroyed(EventArgs e)
    {
        desktop.Unregister();
        NetworkChange.NetworkAddressChanged -= NetworkChanged;
        base.OnHandleDestroyed(e);
    }
    void NetworkChanged(object? sender, EventArgs args)
    {
        if (closing || !IsHandleCreated) return;
        try { BeginInvoke(() => _ = RefreshLocalAddress()); } catch (InvalidOperationException) { }
    }
    async Task<IPAddress[]> RefreshLocalAddress()
    {
        int revision = ++addressRevision;
        var target = screenPeers.Addresses.FirstOrDefault();
        var addresses = await Task.Run(() => LocalIPv4.Read(target));
        if (!closing && !IsDisposed && revision == addressRevision)
            machine.Text = $"This PC  ·  {Environment.MachineName}\nIPv4  ·  {addresses.FirstOrDefault()?.ToString() ?? "Unavailable"}";
        return addresses;
    }
    static Panel ListArea(DeskList list, Label empty)
    {
        var panel = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 6), Tag = Tone.Surface };
        empty.Dock = DockStyle.Fill; empty.AutoSize = false; empty.TextAlign = ContentAlignment.MiddleCenter;
        panel.Controls.Add(list); panel.Controls.Add(empty); empty.BringToFront();
        list.Visible = false;
        return panel;
    }
    IEnumerable<MonitorSession> ScreenSessions() => primaryScreen == null ? screenPeers.Sessions : screenPeers.Sessions.Prepend(primaryScreen);
    MonitorChoice[] ScreenChoices() => ScreenSessions().SelectMany(s => s.Choices).OrderBy(c => c.Session.Name).ThenBy(c => c.Number).ToArray();
    void ManageScreenPeers(IPAddress? selected = null)
    {
        if (peerDialog == null)
        {
            peerDialog = new(screenPeers, settings.Appearance);
            peerDialog.FormClosed += (_, _) => peerDialog = null;
            peerDialog.Show(this);
        }
        if (selected != null) peerDialog.RefreshPeers(selected);
        peerDialog.Activate();
    }
    void ScreensChanged()
    {
        if (closing || !IsHandleCreated) return;
        if (listenToDesktop)
            desktop.SetInputSharing((peer != null && active.HasFlag(Sharing.Mouse)) ||
                screenPeers.Sessions.Any(s => s.Desktop?.Active.HasFlag(Sharing.Mouse) ?? s.CanPoint));
        RefreshComputers();
        RefreshPointerLayout();
        if (peer == null)
        {
            int count = screenPeers.Sessions.Count();
            state.Text = count switch { 0 => "Disconnected", 1 => $"Connected to {screenPeers.Sessions.First().Name}", _ => $"{count} computers connected" };
            if (listenToDesktop) UpdateGroupControls();
        }
        var choices = ScreenChoices();
        project.Enabled = choices.Length > 0;
        restore.Enabled = ActionEnabled(DeskAction.Recover);
        picker?.UpdateChoices(choices);
        peerDialog?.RefreshPeers();
        var sending = ScreenSessions().Where(s => s.Sending > 0).Select(s => s.Name).ToArray();
        stopScreens.Visible = screenStatus.Visible = sending.Length > 0;
        screenStatus.Text = "Projecting to " + string.Join(", ", sending);
        if (listenToDesktop)
        {
            var warning = hotkeys.Update(Handle, settings.Shortcuts, ActionEnabled);
            shortcutWarning.Text = warning ?? ""; shortcutWarning.Visible = warning != null;
        }
    }
    void RefreshPointerLayout()
    {
        if (closing) return;
        var choices = screenPeers.Sessions.Where(s => !Equals(s.Address,peer?.RemoteAddress))
            .OrderBy(s => s.Address?.ToString(),StringComparer.Ordinal).SelectMany(s => s.Desktop != null ? s.Inventory : s.PointerDisplays).ToArray();
        if (choices.Length == 0 || pointerLayout?.PrimaryPlan != layout?.Plan || pointerLayout?.Extras.SequenceEqual(choices) != true)
        {
            if (pointerLayout != null)
                foreach (var choice in pointerLayout.Extras) choice.Session.PointerStopped = null;
            pointerLayout = choices.Length == 0 ? null : new(topology,layout,pairedName,choices,listenToDesktop);
            layoutVersion = pointerLayout?.Map.Plan.GroupVersion ?? 0;
            layoutAuthor = pointerLayout?.Map.Plan.GroupAuthor ?? Guid.Empty;
            if (layoutVersion > 0 && layoutAuthor == Guid.Empty) layoutAuthor = deviceId;
            if (pointerLayout is { Group:true } group)
                foreach (var member in group.Computers) member.Peer.Send(Kind.RequestGroupLayout,true);
        }
        if (pointerLayout == null || pointer != null)
        {
            screenPointer?.Dispose();
            screenPointer = null;
        }
        else if (screenPointer == null)
        {
            screenPointer = new(null,null,pointerLayout.Map,null,desktop: listenToDesktop ? desktop : null);
            if (listenToDesktop) screenPointer.InstallHooks();
        }
        var bridge = pointer ?? screenPointer;
        if (bridge != null)
        {
            bridge.UseScreens(pointerLayout);
            if (pointerLayout?.Group == true) bridge.RemoteShortcut = chord =>
            {
                if (hotkeys.Find(chord) is not { } action) return false;
                if (action == DeskAction.Project && bridge.ControlledComputer is { } dest) dest.Peer.Send(Kind.MonitorPicker,true);
                else BeginInvoke(() => RunAction(action));
                return true;
            };
            bridge.Crossing = settings.Crossing;
            bridge.ScreenShortcut = chord =>
            {
                if (hotkeys.Find(chord) != DeskAction.Recover) return false;
                BeginInvoke(RecoverAll); return true;
            };
            if (pointerLayout != null)
                foreach (var choice in pointerLayout.Extras)
                    choice.Session.PointerStopped = () => bridge.PeerPointerStopped(choice.Session);
        }
        arrangement.SetLayout(pointerLayout?.Map ?? layout,pointerLayout?.Labels);
        editLayout.Visible = pointerLayout != null || layout?.Editable == true;
    }
    void ProjectScreen()
    {
        if (closing) return;
        if (picker != null) { picker.Activate(); return; }
        var choices = ScreenChoices();
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        void Open(MonitorChoice choice) { if (ScreenChoices().Contains(choice)) choice.Session.Open(choice.Monitor, area); }
        if (choices.Length == 0) { Status("Pair a computer and enable window sharing to project a screen."); return; }
        if (choices.Length == 1) { Open(choices[0]); return; }
        picker = new(area, settings.Appearance, Open);
        picker.FormClosed += (_, _) => picker = null;
        picker.UpdateChoices(choices); picker.Show(); picker.Activate();
    }
    bool ActionEnabled(DeskAction action) => action switch
    {
        DeskAction.Project => ScreenSessions().Any(s => s.Available),
        DeskAction.History => ClipboardPeers.Any() || pointer != null && active.HasFlag(Sharing.Clipboard),
        DeskAction.Files => FileRecipient?.Active.HasFlag(Sharing.Files) == true || pointer != null && active.HasFlag(Sharing.Files),
        DeskAction.Recover => pointer != null || screenPeers.Sessions.Any(),
        DeskAction.Performance => pointer != null || screenPeers.Desktops.Any(),
        _ => false
    };
    void RecoverAll()
    {
        foreach (var session in ScreenSessions().ToArray()) session.StopAll();
        pointer?.Recover();
        screenPointer?.Recover();
        foreach (var c in screenPeers.Desktops) { c.Windows.RestoreAll(); c.Peer.Send(Kind.RecoverWindows,0); }
    }
    void RunAction(DeskAction action)
    {
        if (!ActionEnabled(action) || closing) return;
        if (action == DeskAction.Recover) { RecoverAll(); return; }
        if (!Enabled) return; // A local modal dialog already owns keyboard focus.
        if (action == DeskAction.Project) { ProjectScreen(); return; }
        (pointer ?? screenPointer)?.BringPointerBack();
        if (action == DeskAction.History) { Show(); if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal; Activate(); history.Focus(); }
        else if (action == DeskAction.Files) files.PerformClick();
        else if (action == DeskAction.Performance) stats.PerformClick();
    }
    void UpdateShortcutHint()
    {
        var chord = settings.Shortcuts.History;
        historyShortcut.Text = chord == Keys.None ? "" : $"{ActionShortcuts.Format(chord)} opens history";
        historyShortcut.Visible = chord != Keys.None;
    }
    void DisplayChanged(object? sender, EventArgs args)
    {
        if (!IsHandleCreated || closing) return;
        try { BeginInvoke(() => { if (!closing) { pendingTopology = null; displaySettle.Stop(); displaySettle.Start(); } }); }
        catch (InvalidOperationException) { }
    }
    void CheckTopology()
    {
        if (listenToDesktop) desktop.Poll();
        if (desktop.DisplayOff || desktop.Blocked) { pendingTopology = null; return; }
        ObserveTopology(DesktopTopology.Read());
    }
    internal void ObserveTopology(DesktopTopology current)
    {
        if (!topology.Matches(current))
        {
            // DisplayPort monitors can disappear briefly while power is changing.
            if (pendingTopology?.Matches(current) != true) { pendingTopology = current; return; }
            topology = current;
            screenPeers.DisconnectAll();
            if (peer != null) Detach("Display arrangement changed. Pair again to update the shared edge.");
        }
        pendingTopology = null;
        displaySettle.Stop();
    }
    void Status(string message)
    {
        if (closing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => Status(message)); } catch (InvalidOperationException) { }
            return;
        }
        detail.Text = message;
    }
    void Buttons(bool busy)
    {
        networkAccess.Enabled = listenToDesktop && !busy;
        side.Enabled = !busy;
        editLayout.Visible = pointerLayout != null || layout?.Editable == true;
        side.Visible = layout?.Editable != true;
        UpdateComputerSelection();
        if (nearby != null) nearby.Available = !busy;
        disconnect.Visible = disconnect.Enabled = busy;
        disconnect.Text = busy && peer == null ? "Cancel" : "Disconnect";
        files.Enabled = active.HasFlag(Sharing.Files);
        restore.Enabled = ActionEnabled(DeskAction.Recover);
        history.Enabled = active.HasFlag(Sharing.Clipboard);
        use.Enabled = history.Enabled && history.SelectedItem != null;
        noHistory.Visible = history.Items.Count == 0;
        history.Visible = history.Items.Count > 0;
        noHistory.Text = peer == null ? "Clipboard history appears after pairing." :
            history.Enabled ? "Copied items will appear here." : "Clipboard sharing is off.";
    }
    internal void UseSettings(DeskSettings selected)
    {
        var previous = settings.Features;
        bool themeChanged = settings.Appearance != selected.Appearance;
        settings = selected;
        if (themeChanged)
        {
            DeskStyle.Apply(this, settings.Appearance);
            if (guide != null) DeskStyle.Apply(guide, settings.Appearance);
            if (performanceForm != null) DeskStyle.Apply(performanceForm, settings.Appearance);
        }
        UpdateShortcutHint();
        if (previous != selected.Features && peer != null)
        {
            // Withdrawing permission takes effect locally now. Wait for the peer's
            // ordered acknowledgement before accepting data for a re-enabled feature.
            acknowledged &= selected.Features;
            peer.Send(Kind.SharingChanged, new SharingUpdate(++preferenceRevision, selected.Features));
        }
        ApplySettings();
        screenPeers.SettingsChanged();
    }
    void ApplySettings()
    {
        if (pointer == null || windows == null || clipboard == null) return;
        var previous = active;
        active = settings.Features & acknowledged & remoteFeatures & Sharing.All;
        if (listenToDesktop) SetInputThreadPriority((active & (Sharing.Mouse | Sharing.Windows)) != 0);
        pointer.SetSharing(active);
        pointer.Crossing = settings.Crossing;
        windows.SetCaptureEnabled(active.HasFlag(Sharing.Windows));
        if (previous.HasFlag(Sharing.Windows) && !active.HasFlag(Sharing.Windows)) windows.StopSharing();
        if (previous.HasFlag(Sharing.Files) && !active.HasFlag(Sharing.Files)) edgeFiles?.CancelSharing();
        windows.Tiling = settings.Tiling;
        windows.ConfigureStream(settings.Stream);
        clipboard.SetSharing(active);
        if (listenToDesktop && previous.HasFlag(Sharing.Clipboard) != active.HasFlag(Sharing.Clipboard))
        {
            observe.Stop();
            sequence = Win.GetClipboardSequenceNumber();
            if (active.HasFlag(Sharing.Clipboard))
            {
                listeningClipboard = Win.AddClipboardFormatListener(Handle);
            }
            else
            {
                if (listeningClipboard) Win.RemoveClipboardFormatListener(Handle);
                listeningClipboard = false;
            }
        }
        primaryScreen?.Configure(active, settings.Stream);
        ScreensChanged();
        sharingState.Text = active == Sharing.None ? "All sharing is off" : $"Sharing · {active:G}";
        sharingState.Visible = true;
        Buttons(true);
    }
    void UpdateComputerSelection()
    {
        var selected = computers.SelectedItem as ComputerRow;
        bool busy = selected != null && screenPeers.Busy(selected.Address);
        connect.Text = "Connect";
        connect.Enabled = selected != null && screenPeers.Ready(selected.Address) && !busy;
        connect.Visible = !busy;
        disconnect.Visible = disconnect.Enabled = busy || peer != null;
        disconnect.Text = selected != null && busy && screenPeers.Session(selected.Address) == null ? "Cancel" : "Disconnect";
        if (peer == null) files.Enabled = FileRecipient?.Active.HasFlag(Sharing.Files) == true;
        if (layout == null) arrangement.SetPeer(selected?.Nearby?.Name);
    }
    void RefreshComputers()
    {
        if (closing) return;
        var rows = ComputerRow.List(nearby?.Computers ?? [], peer?.RemoteAddress, pairedName, screenPeers);
        if (computers.Items.Cast<ComputerRow>().SequenceEqual(rows)) return;
        var selection = (computers.SelectedItem as ComputerRow)?.Address;
        computers.BeginUpdate();
        computers.Items.Clear();
        computers.Items.AddRange(rows);
        computers.SelectedIndex = Array.FindIndex(rows, row => row.Address.Equals(selection));
        if (computers.SelectedIndex < 0 && rows.Length > 0) computers.SelectedIndex = 0;
        computers.EndUpdate();
        noComputers.Visible = computers.Items.Count == 0;
        computers.Visible = computers.Items.Count > 0;
    }

    internal async Task RunSession(Peer session, CancellationToken token)
    {
        peer = session;
        acknowledged = settings.Features; preferenceRevision = 0;
        Buttons(true);
        var bounds = SystemInformation.VirtualScreen;
        localHello = new DeskHello(2, Environment.MachineName, bounds.Width, bounds.Height, side.SelectedIndex == 0, settings.Features,
            VideoCodec.VideoDecoderMask(), CaptionUpdates: true, LatencyProbe: true, ViewVisibility: true, Displays: DisplayInfo.Read(bounds),
            LayoutNode: deviceId, Organizer: false, SavedLayout: pairedName == null ? null : ScreenPlan.Load(pairedName), MonitorProjection: true, WindowIcons: true);
        session.Send(Kind.Hello, localHello);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var controls = new ControlDispatchWindow();
        // A peer can disconnect while Windows is still tracking a held caption button.
        // Unstick that native loop so the normal session cleanup can run.
        using var release = session.Token.Register(() =>
        {
            void Release() { if (peer == session) pointer?.ReleaseReceived(); }
            if (controls.OnOwnerThread) Release();
            else controls.Post(Release);
        });
        await Task.Run(() => session.Run(async packet =>
        {
            if (session.Split && Peer.IsData(packet.Kind)) await ready.Task.WaitAsync(session.Token).ConfigureAwait(false);
            if (packet.Kind == Kind.FileChunk) { WriteChunk(session, packet); return; }
            await OnUi(session, packet, controls).ConfigureAwait(false);
            if (packet.Kind == Kind.Hello) ready.TrySetResult();
        }), token);
    }
    // File data goes to disk on the connection's reader thread. The UI thread also runs the
    // input hooks, so a slow disk there would stall the pointer on the whole desktop.
    void WriteChunk(Peer session, Packet packet)
    {
        if (closing || session != peer) return;
        var files = clipboard ?? throw new InvalidDataException("Expected display information.");
        files.FilePacket(packet);
    }
    internal Sharing ActiveSharing => active;
    internal Sharing? PeerFeatures => layout == null ? null : remoteFeatures;
    internal DeskLayout? ScreenLayout => layout;
    internal string SessionStatus => detail.Text;
    internal void InstallInputHooks() => (pointer ?? throw new InvalidOperationException("Input is not paired.")).InstallHooks();
    Task OnUi(Peer session, Packet packet, ControlDispatchWindow controls)
    {
        if (closing || !IsHandleCreated) return Task.CompletedTask;
        ControlMessage? pointerMessage = packet.Kind switch
        {
            Kind.Mouse => new ControlMessage(packet.Kind, packet.Read<MouseSample>()),
            Kind.WindowInput => new ControlMessage(packet.Kind, packet.Read<WindowEvent>()),
            _ => null
        };
        if (pointerMessage is { IsMotion: true } report &&
            controls.PostPointer(report, async input =>
            {
                if (peer != session || session.Token.IsCancellationRequested) return;
                try { await ApplyPointer(input); }
                catch (Exception ex) { if (peer == session) Detach(ex.Message); }
            }))
            return Task.CompletedTask;
        // A copied image is megabytes of JSON. Parse it here, on the reader thread.
        Clip? clip = packet.Kind == Kind.Clip ? packet.Read<Clip>() : null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            async void Apply()
            {
                try
                {
                    if (session == peer && !session.Token.IsCancellationRequested)
                    {
                        if (pointerMessage is { } input)
                        {
                            if (input.Value is MouseSample { Message: Win.LeftDown } press)
                                controls.TrackingOwnPress = active.HasFlag(Sharing.Mouse) && press.OutsideDesk == null &&
                                    layout != null && controls.OwnsWindowAt(layout.FromWire(new(press.X, press.Y)));
                            else if (input.Value is MouseSample { Message: Win.LeftUp }) controls.TrackingOwnPress = false;
                            await ApplyPointer(input, packet.ReceivedAt).ConfigureAwait(false);
                        }
                        else if (MonitorSession.Handles(packet.Kind))
                        {
                            if (primaryScreen != null) await primaryScreen.Receive(packet, controls);
                        }
                        else if (packet.Kind == Kind.Frame)
                        {
                            if (active.HasFlag(Sharing.Windows) && windows != null) await windows.Frame(packet);
                        }
                        else
                        {
                            if (packet.Kind is Kind.ReleaseInput or Kind.RecoverWindows) controls.TrackingOwnPress = false;
                            Dispatch(session, packet, clip);
                        }
                    }
                    done.TrySetResult();
                }
                catch (Exception ex) { done.TrySetException(ex); }
            }
            if (session.Split && Peer.IsData(packet.Kind)) BeginInvoke((Action)Apply);
            else controls.Post(Apply);
        }
        catch (InvalidOperationException) { done.TrySetCanceled(); }
        return done.Task.WaitAsync(session.Token);
    }
    Task ApplyPointer(ControlMessage input, long receivedAt = 0)
    {
        if (pointer == null || windows == null) throw new InvalidDataException("Expected display information.");
        if (input.Value is WindowEvent windowEvent) return active.HasFlag(Sharing.Windows) ? windows.Input(windowEvent, receivedAt) : Task.CompletedTask;
        return pointer.Receive((MouseSample)input.Value);
    }
    void Dispatch(Peer session, Packet p, Clip? clip = null)
    {
        if (p.Kind == Kind.Hello && layout == null)
        {
            var hello = p.Read<DeskHello>();
            if (hello.Version != 2) throw new InvalidDataException("Update DeskPortal on both PCs to use sharing settings.");
            if (hello.Width is < 1 or > 65535 || hello.Height is < 1 or > 65535) throw new InvalidDataException("Invalid display size.");
            remoteFeatures = hello.Features;
            session.VideoDecoders = hello.VideoDecoders;
            session.CaptionUpdates = hello.CaptionUpdates;
            session.WindowIcons = hello.WindowIcons;
            session.LatencyProbe = hello.LatencyProbe;
            session.ViewVisibility = hello.ViewVisibility;
            if (!NearbyComputers.ValidName(hello.Name) || (pairedName != null && pairedName != hello.Name))
                throw new InvalidDataException("Unexpected computer name.");
            pairedName = hello.Name;
            layout = OpenLayout(hello);
            if (hello.MonitorProjection && hello.Displays != null)
                primaryScreen = new(session, hello.Name, hello.Displays, this, monitorInput, Status, ScreensChanged,desktop:listenToDesktop ? desktop : null);
            side.SelectedIndex = layout.Right ? 0 : 1;
            arrangement.SetPeer(hello.Name);
            arrangement.SetLayout(layout);
            windows = new WindowDesk(this, session, layout, Status,listenToDesktop ? desktop : null);
            performance = new(session, windows, hello.Name);
            performance.Start();
            performanceForm?.Render(performance);
            performanceTimer.Start();
            clipboard = new SharedClipboard(session, Status, RefreshHistory);
            edgeFiles = new EdgeFiles(layout, session, clipboard, Status);
            clipboard.TakeDropDestination = edgeFiles.TakeDestination;
            pointer = new PointerBridge(session, windows, layout, edgeFiles, desktop: listenToDesktop ? desktop : null);
            pointer.RemoteShortcut = chord =>
            {
                if (hotkeys.Find(chord) is not { } action || (!Enabled && action != DeskAction.Recover)) return false;
                if (action == DeskAction.Project)
                {
                    if (primaryScreen == null) return false;
                    session.Send(Kind.MonitorPicker, true);
                }
                else BeginInvoke(() => { if (peer == session) RunAction(action); });
                return true;
            };
            if (listenToDesktop) InstallInputHooks();
            ApplySettings();
            state.Text = $"Connected to {hello.Name}";
            Status("Drag a window across the shared edge to use it on the other computer.");
            Buttons(true); return;
        }
        if (clipboard == null || windows == null || pointer == null || layout == null) throw new InvalidDataException("Expected display information.");
        if (!active.HasFlag(Sharing.Windows) && p.Kind is Kind.Window or Kind.Frame or Kind.WindowPlaced or Kind.EndWindow or
            Kind.ViewCommand or Kind.HomePreview or Kind.ClearHomePreview or Kind.ReturnWindow or Kind.WindowCaption or Kind.ResizeWindow or Kind.WindowResized or
            Kind.ViewVisibility or Kind.WindowIcon) return;
        if (!active.HasFlag(Sharing.Files) && p.Kind is Kind.FileDropQuery or Kind.FileDropReply) return;
        switch (p.Kind)
        {
            case Kind.MonitorPicker when primaryScreen != null:
                if (active.HasFlag(Sharing.Mouse) && Enabled) ProjectScreen();
                break;
            case Kind.ScreenLayout:
                var change = p.Read<ScreenLayoutChange>();
                if (!layout.Editable || change.Revision < 1 || change.Revision >= long.MaxValue)
                    throw new InvalidDataException("Invalid screen layout update.");
                if (change.Revision > layoutRevision || (change.Revision == layoutRevision && !lastLayoutFromLeader && !layoutLeader))
                    ChangeLayout(change.Plan.Reverse(),change.Revision,!layoutLeader);
                break;
            case Kind.TimedPing: break; // Measure the same UI dispatch used by ordered input.
            case Kind.SharingChanged: case Kind.TransferSharingChanged when session.Split:
                var update = p.Read<SharingUpdate>();
                var changedMask = PolicyMask(session, p.Kind);
                remoteFeatures = (remoteFeatures & ~changedMask) | (update.Features & changedMask);
                ApplySettings();
                session.Send(p.Kind == Kind.SharingChanged ? Kind.SharingAck : Kind.TransferSharingAck, update.Revision);
                break;
            case Kind.SharingAck: case Kind.TransferSharingAck when session.Split:
                if (p.Read<long>() == preferenceRevision)
                {
                    var ackMask = PolicyMask(session, p.Kind);
                    acknowledged = (acknowledged & ~ackMask) | (settings.Features & ackMask);
                    ApplySettings();
                }
                break;
            case Kind.Key: pointer.Receive(p.Read<KeySample>()); break;
            case Kind.ReleaseInput: pointer.ReleaseReceived(); break;
            case Kind.RecoverWindows: pointer.Reclaim(); edgeFiles?.Reset(); windows.RestoreAll(); break;
            case Kind.FileDropQuery: edgeFiles?.Query(p.Read<DropQuery>()); break;
            case Kind.FileDropReply: edgeFiles?.Reply(p.Read<DropReply>()); break;
            case Kind.Clip: clipboard.Receive(clip ?? p.Read<Clip>()); break;
            case Kind.FileStart: case Kind.FileChunk: case Kind.FileEnd: case Kind.FileCancel: clipboard.FilePacket(p); break;
            default: ComputerSession.DispatchWindow(session,windows,layout,p); break;
        }
    }
    static Sharing PolicyMask(Peer session, Kind kind)
    {
        if (!session.Split) return Sharing.All;
        return kind is Kind.TransferSharingChanged or Kind.TransferSharingAck ? TransferFeatures : Sharing.Mouse | Sharing.Windows;
    }
    DeskLayout OpenLayout(DeskHello remote)
    {
        var local = localHello!;
        var bounds = SystemInformation.VirtualScreen;
        var size = new Size(remote.Width,remote.Height);
        if (remote.Displays == null) return new(bounds,size,!remote.PeerRight);
        if (remote.LayoutNode == Guid.Empty || remote.LayoutNode == deviceId ||
            !DisplayInfo.Valid(remote.Displays,size) || !DisplayInfo.Valid(local.Displays,bounds.Size))
            throw new InvalidDataException("Invalid display inventory.");
        layoutLeader = local.Organizer != remote.Organizer ? local.Organizer : deviceId.CompareTo(remote.LayoutNode) < 0;
        bool right = layoutLeader ? local.PeerRight : !remote.PeerRight;
        var map = new DeskLayout(bounds,size,right,local.Displays!,remote.Displays);
        var first = layoutLeader ? local.SavedLayout : remote.SavedLayout?.Reverse();
        var second = layoutLeader ? remote.SavedLayout?.Reverse() : local.SavedLayout;
        if (map.Validate(first,out _) == null) map.Apply(first!);
        else if (map.Validate(second,out _) == null) map.Apply(second!);
        else if (!layoutLeader) map.Apply(DeskLayout.Default(remote.Displays,local.Displays!,remote.PeerRight).Reverse());
        return map;
    }
    void EditLayout()
    {
        if (pointerLayout is { } extended)
        {
            using var all = new LayoutEditor(extended.Map,pairedName ?? "",settings.Appearance,extended.Labels);
            if (all.ShowDialog(this) != DialogResult.OK) return;
            if (extended != pointerLayout) { Status("Paired screens changed. Reopen the layout editor."); return; }
            var selected = extended.Group ? all.Selection with { GroupVersion = layoutVersion + 1, GroupAuthor = deviceId } : all.Selection;
            (pointer ?? screenPointer)?.Reclaim();
            if (listenToDesktop)
                try { selected.Save(extended.StorageKey); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status($"Could not save the screen layout. {e.Message}"); return; }
            var pairPlan = extended.ForPrimary(selected);
            if (layout?.Editable == true && layout.Validate(pairPlan,out _) == null) ShareLayout(pairPlan);
            pointerLayout?.Map.Apply(selected);
            if (pointerLayout is { Group:true } group) { group.UpdateComputers(); SendGroupLayout(group); }
            arrangement.SetLayout(pointerLayout?.Map ?? layout,pointerLayout?.Labels);
            Status("Screen layout updated.");
            return;
        }
        if (layout is not { Editable: true } map || pairedName == null) return;
        long openedAt = layoutRevision;
        using var editor = new LayoutEditor(map,pairedName,settings.Appearance);
        if (editor.ShowDialog(this) != DialogResult.OK || map != layout || peer == null) return;
        if (openedAt != layoutRevision) { Status("The other PC changed the layout. Reopen the editor to use its latest positions."); return; }
        ShareLayout(editor.Selection);
    }
    internal void ShareLayout(ScreenPlan plan)
    {
        if (peer == null || layout?.Editable != true) return;
        ChangeLayout(plan,checked(layoutRevision+1),layoutLeader);
        peer.Send(Kind.ScreenLayout,new ScreenLayoutChange(layoutRevision,plan));
    }
    void ChangeLayout(ScreenPlan plan,long revision,bool fromLeader)
    {
        if (layout!.Validate(plan,out _) is { } error) throw new InvalidDataException(error);
        pointer?.Reclaim(); windows?.CancelDrag(); edgeFiles?.CancelSharing();
        layout.Apply(plan); layoutRevision = revision; lastLayoutFromLeader = fromLeader;
        RefreshPointerLayout();
        Status("Screen layout updated.");
        if (listenToDesktop)
            try { plan.Save(pairedName!); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Status($"Screen layout applied for this session. Could not save it. {e.Message}"); }
    }
    void RefreshHistory()
    {
        history.BeginUpdate(); history.Items.Clear();
        var items = ClipboardPeers.SelectMany(c => c.Clipboard.History).Concat(clipboard?.History ?? [])
            .DistinctBy(i => i.Clip.Id).OrderByDescending(i => i.Clip.Clock).ThenByDescending(i => i.Clip.Id).Take(20).ToArray();
        history.Items.AddRange(items);
        if (history.Items.Count > 0) history.SelectedIndex = 0;
        history.EndUpdate();
        noHistory.Visible = history.Items.Count == 0;
        history.Visible = history.Items.Count > 0;
    }
    void Detach(string reason)
    {
        SetInputThreadPriority(false);
        observe.Stop();
        performanceTimer.Stop(); performance?.Dispose(); performance = null;
        if (!closing) performanceForm?.Render(null);
        if (listeningClipboard) Win.RemoveClipboardFormatListener(Handle);
        listeningClipboard = false;
        if (IsHandleCreated) hotkeys.Clear(Handle);
        shortcutWarning.Visible = false;
        pointer?.Dispose(); pointer = null;
        primaryScreen?.Dispose(); primaryScreen = null;
        edgeFiles?.Dispose(); edgeFiles = null;
        windows?.Dispose(); windows = null;
        clipboard?.Dispose(); clipboard = null;
        peer?.Dispose(); peer = null; layout = null;
        pairedName = null; localHello = null; layoutRevision = 0; lastLayoutFromLeader = false;
        arrangement.SetLayout(null);
        remoteFeatures = active = Sharing.None;
        sharingState.Visible = false;
        streamState.Visible = false;
        if (closing) return;
        history.Items.Clear();
        state.Text = "Disconnected"; Status(reason); Buttons(false); ScreensChanged();
    }
    void SetInputThreadPriority(bool enabled)
    {
        if (enabled) inputThreadPriority ??= InputThreadPriority.Raise();
        else
        {
            inputThreadPriority?.Dispose();
            inputThreadPriority = null;
        }
    }
    protected override void WndProc(ref Message m)
    {
        if (listenToDesktop && m.Msg == DesktopAvailability.PollMessage) { desktop.Poll(); return; }
        if (listenToDesktop && (m.Msg == 0x218 || m.Msg == 0x2B1)) desktop.Message(m.Msg, m.WParam, m.LParam);
        if (m.Msg == 0x31D && listeningClipboard)
        {
            uint next = Win.GetClipboardSequenceNumber();
            if (next != sequence) { sequence = next; clipboardRetries = 0; observe.Stop(); observe.Start(); }
        }
        if (m.Msg == 0x312 && hotkeys.Matches((DeskAction)(int)m.WParam, m.LParam)) RunAction((DeskAction)(int)m.WParam);
        base.WndProc(ref m);
    }
}
