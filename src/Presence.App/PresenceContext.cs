using Microsoft.Win32;
using Presence.Core;

namespace Presence.App;

internal sealed partial class PresenceContext : ApplicationContext
{
    public PresenceEngine Engine { get; }
    public Repository Store { get; }
    public string Status { get; private set; } = "Finding your local network…";
    public string NetworkLabel { get; private set; } = "";
    public string DefaultNetworkName { get; private set; } = "";
    private string networkDescription = "";
    public bool Monitoring { get; private set; }
    public bool IsScanning => scanning;
    public bool ScanningPaused { get; private set; }
    public bool Stopping { get; private set; }
    public string NetworkScope => IsFollower ? linkState?.Scope ?? "" : Monitoring ? (demo && Engine.Network == "" ? "demo" : Engine.Network) : "";
    public CancellationToken Token => cancel.Token;
    public event Action? Changed;
    private readonly CancellationTokenSource cancel = new();
    private readonly Discovery discovery = new();
    private readonly NotifyIcon tray;
    private readonly MainWindow window;
    private readonly System.Windows.Forms.Timer timer;
    private readonly System.Windows.Forms.Timer repaint;
    private readonly System.Windows.Forms.Timer reconnect;
    private readonly FloatingAlerts alerts;
    private bool scanning;
    private bool suspended;
    private CancellationTokenSource? scanCancellation;
    private int epoch;
    private readonly bool demo;
    private bool refreshQueued;
    private bool dirty;
    private bool resourcesDisposed;
    private string adapterId = "";
    private DateTimeOffset lastSaved;
    private readonly List<PresenceEvent> pendingEvents = [];
    private readonly Dictionary<string, Observation> pendingObservations = [];
    public PresenceContext(string dataDir, bool demoMode, bool hidden, LinkConfig? link = null)
    {
        demo = demoMode;
        linkClient = link?.Role == "client" ? new PresenceLinkClient(link) : null;
        Store = new Repository(System.IO.Path.Combine(dataDir, IsFollower ? "link-cache" : "", "presence.db"));
        StartupTrace.Mark("database-open");
        var data = Store.Load();
        if (demo) SeedDemo(data);
        Engine = new(data);
        if (!demo) Engine.ResetNetwork();
        ApplyStartup(data.Settings.StartWithWindows);
        if (!demo && !IsFollower) Store.Save(data);
        window = new MainWindow(this); _ = window.Handle;
        alerts = new FloatingAlerts(() => Engine.Data.Settings, () => Screen.FromControl(window).WorkingArea, Activate, action => { if (!Stopping && !window.IsDisposed) window.BeginInvoke(action); });
        StartupTrace.Mark("window-created");
        tray = new NotifyIcon { Text = "Presence · starting", Icon = PresenceIcons.Tray, Visible = true };
        var menu = new ContextMenuStrip(); menu.Items.Add("Open Presence", null, (_, _) => Activate("")); menu.Items.Add("Activity", null, (_, _) => window.ShowActivity());
        menu.Items.Add("Refresh now", null, async (_, _) => await Scan(true)); if (!IsFollower) menu.Items.Add("Settings", null, (_, _) => window.ShowSettings()); menu.Items.Add(new ToolStripSeparator()); menu.Items.Add("Quit Presence", null, (_, _) => Exit()); tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Activate("");
        timer = new System.Windows.Forms.Timer { Interval = 250 }; timer.Tick += async (_, _) => { timer.Interval = IsFollower ? 4000 : Engine.Data.Settings.ScanIntervalSeconds * 1000; await Scan(); }; timer.Start();
        repaint = new System.Windows.Forms.Timer { Interval = 250 }; repaint.Tick += (_, _) => { if (dirty && !Stopping) { dirty = false; Refresh(); } }; repaint.Start();
        reconnect = new System.Windows.Forms.Timer { Interval = 750 };
        reconnect.Tick += async (_, _) => { reconnect.Stop(); await Scan(true); };
        adapterId = data.Settings.InterfaceId;
        SystemEvents.PowerModeChanged += PowerChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += NetworkChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += NetworkAvailabilityChanged;
        StartupTrace.Mark("tray-created; hidden=" + hidden);
        if (link?.Role == "host") StartLinkHost(link);
        if (!hidden) window.Show();
        StartupTrace.Mark("window-visible=" + window.Visible);
        if (demo) { NetworkLabel = "Preview · fictional devices"; Status = "Preview mode · no network scanning or notifications"; Monitoring = true; Refresh(); }
    }
    public void Activate(string mac)
    {
        if (Stopping || window.IsDisposed) return;
        if (window.InvokeRequired) { window.BeginInvoke(() => Activate(mac)); return; }
        window.Show(); window.WindowState = FormWindowState.Normal; window.Activate();
        if (mac != "") { var device = Engine.Data.Devices.FirstOrDefault(d => d.Mac == mac); if (device is not null) window.ShowDevice(device); }
    }
    public void ExportPreview(string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        using var bitmap = new Bitmap(window.ClientSize.Width, window.ClientSize.Height);
        window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, window.ClientSize));
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
    public void ExportAlertPreview(string path) => alerts.ExportPreview(path);
    public void ExportSettingsPreview(string path)
    {
        Engine.Data.Settings.Theme = "Dark";
        using var preview = new SettingsWindow(this);
        _ = preview.Handle;
        var bitmap = new Bitmap(preview.ClientSize.Width, preview.ClientSize.Height);
        preview.DrawToBitmap(bitmap, new Rectangle(Point.Empty, preview.ClientSize));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        bitmap.Dispose();
    }
    public async Task Scan(bool requested = false)
    {
        if (IsFollower) { if (!suspended) await PollLink(); return; }
        if (linkHostConfig is not null) StartLinkHost(linkHostConfig);
        if (ScanningPaused || suspended || demo || Stopping || reconnect.Enabled) return;
        if (scanning) { if (requested) refreshQueued = true; return; }
        scanning = true; dirty = true; var generation = epoch;
        using var scanCancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        scanCancellation = scanCancel;
        try
        {
            var devices = Engine.Data.Devices.Select(d => new Device { Mac = d.Mac, Ip = d.Ip, Network = d.Network, Kind = d.Kind }).ToList();
            var progress = new Progress<ScanResult>(result =>
            {
                if (Stopping || suspended || generation != epoch || result.Scope != discovery.CurrentScope) return;
                ApplyResult(result);
            });
            var result = await discovery.ScanAsync(Engine.Data.Settings, devices, scanCancel.Token, progress);
            if (Stopping || suspended || generation != epoch) return;
            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
            if (!Stopping && generation == epoch) { discovery.Reset(); Engine.ResetNetwork(); NetworkLabel = ""; Monitoring = false; Status = "Reconnecting to your network…"; dirty = true; }
        }
        catch (Exception ex)
        {
            if (Stopping || generation != epoch) return;
            Monitoring = false; Engine.ResetNetwork(); discovery.Reset(); NetworkLabel = "";
            Status = ex is IOException ? ex.Message : "Monitoring paused · " + ex.Message;
            Refresh();
        }
        finally
        {
            scanCancellation = null; scanning = false; dirty = true;
            if (refreshQueued && !ScanningPaused && !Stopping && !suspended && !reconnect.Enabled) { refreshQueued = false; window.BeginInvoke(async () => await Scan()); }
        }
    }
    private void ApplyResult(ScanResult result)
    {
        var now = DateTimeOffset.UtcNow;
        var events = Engine.Apply(result.Observations, result.Scope, now, result.InitialSweep, result.EvaluatedMacs, result.IsPartial);
        pendingEvents.AddRange(events);
        foreach (var observation in result.Observations.Where(o => o.Signal != "identity-only")) pendingObservations[observation.Mac] = observation;
        Monitoring = true; networkDescription = result.Description;
        DefaultNetworkName = NetworkNames.Default(result.Ssid, result.Description);
        UpdateNetworkLabel();
        Status = result.InitialSweep ? "Learning the network…" : "Monitoring · updated " + now.ToLocalTime().ToString("T") + linkProblem;
        foreach (var e in events) Notify(e);
        try { Flush(events.Count > 0); }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException) { Status = "History save pending · " + ex.Message; }
        dirty = true;
    }
    private void Flush(bool force)
    {
        if (!force && DateTimeOffset.UtcNow - lastSaved < TimeSpan.FromSeconds(10)) return;
        Store.Save(Engine.Data, pendingEvents, pendingObservations.Values);
        pendingEvents.Clear(); pendingObservations.Clear(); lastSaved = DateTimeOffset.UtcNow;
    }
    private void Notify(PresenceEvent e)
    {
        if (!Engine.Data.Settings.Allows(e, DateTimeOffset.Now) || demo) return;
        try
        {
            alerts.Show(e.Message, "Local network · click to open device", e.Mac ?? "");
        }
        catch (Exception ex) { Status = "Monitoring · notifications unavailable: " + ex.Message; }
    }
    public void TestNotification()
    {
        if (demo) return;
        try { alerts.Show("Presence is ready", "Test alert · click to open Presence", "", immediate: true); }
        catch (Exception ex) { MessageBox.Show("Could not display the floating alert.\n" + ex.Message, "Presence"); }
    }
    public void Save()
    {
        Engine.ReconcilePeople(DateTimeOffset.UtcNow); Flush(true); timer.Interval = Engine.Data.Settings.ScanIntervalSeconds * 1000;
        if (adapterId != Engine.Data.Settings.InterfaceId) { adapterId = Engine.Data.Settings.InterfaceId; RestartDiscovery(); }
        Refresh();
    }
    public void SaveSettings(Settings settings)
    {
        var previous = Engine.Data.Settings;
        ApplyStartup(settings.StartWithWindows);
        Engine.Data.Settings = settings;
        try { Flush(true); }
        catch
        {
            Engine.Data.Settings = previous;
            ApplyStartup(previous.StartWithWindows);
            throw;
        }
        timer.Interval = settings.ScanIntervalSeconds * 1000;
        if (adapterId != settings.InterfaceId) { adapterId = settings.InterfaceId; RestartDiscovery(); }
        Refresh();
    }
    private void UpdateNetworkLabel()
    {
        var saved = Engine.Data.Networks.FirstOrDefault(n => n.Scope == NetworkScope);
        NetworkLabel = saved is null ? networkDescription : saved.Name + " · saved network\n" + networkDescription;
    }
    public void SaveNetwork(string scope, string name)
    {
        if (IsFollower) { SendLinkCommand(new("network", scope, Name: name)); return; }
        if (scope == "" || scope != NetworkScope) throw new InvalidOperationException("The connected network changed. Reopen Networks and try again.");
        ChangeNetworks(() => NetworkNames.Remember(Engine.Data.Networks, scope, name));
    }
    public void ForgetNetwork(string scope) { if (IsFollower) SendLinkCommand(new("forget", NetworkScope, Name: scope)); else ChangeNetworks(() => Engine.Data.Networks.RemoveAll(n => n.Scope == scope)); }
    private void ChangeNetworks(Action change)
    {
        var previous = Engine.Data.Networks.ToList();
        try { change(); Flush(true); }
        catch { Engine.Data.Networks = previous; throw; }
        if (NetworkScope != "") UpdateNetworkLabel();
        Refresh();
    }
    public void SaveDevice(Device device, string name, DeviceKind kind, string person, bool primary, DeviceCategory? category = null)
    {
        if (IsFollower) { SendLinkCommand(new("device", device.Network, device.Mac, name, kind, person, primary, category, DeviceEditStamp(device))); return; }
        if (!Engine.Data.Devices.Contains(device)) throw new InvalidOperationException("This device is no longer saved. Close its details and refresh the device list.");
        if (kind == DeviceKind.Person && string.IsNullOrWhiteSpace(person)) throw new ArgumentException("Enter a person's name.");
        if (category is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(category));
        var devices = Engine.Data.Devices.Select(d => (Device: d, d.Name, d.Kind, d.PersonId, d.IsPrimary, d.Category)).ToList();
        var people = Engine.Data.People.Select(p => (Person: p, p.State, p.ChangedAt)).ToList();
        try
        {
            device.Name = name.Trim(); device.Kind = kind;
            if (category is { } selectedCategory) device.Category = selectedCategory;
            if (kind != DeviceKind.Ignore && !string.IsNullOrWhiteSpace(person)) Engine.Assign(device, person, primary);
            else { device.PersonId = null; device.IsPrimary = false; }
            Engine.ReconcilePeople(DateTimeOffset.UtcNow); Flush(true);
        }
        catch
        {
            foreach (var old in devices) { old.Device.Name = old.Name; old.Device.Kind = old.Kind; old.Device.PersonId = old.PersonId; old.Device.IsPrimary = old.IsPrimary; old.Device.Category = old.Category; }
            Engine.Data.People.Clear();
            foreach (var old in people) { old.Person.State = old.State; old.Person.ChangedAt = old.ChangedAt; Engine.Data.People.Add(old.Person); }
            throw;
        }
        Refresh();
    }
    public void SetDeviceKinds(IEnumerable<string> macs, DeviceKind kind)
    {
        if (IsFollower) { SendLinkCommand(new("bulk", NetworkScope, Tracking: kind, Macs: macs.ToArray())); return; }
        if (kind is not (DeviceKind.Ignore or DeviceKind.Known)) throw new ArgumentOutOfRangeException(nameof(kind));
        var selected = macs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var devices = Engine.Data.Devices.Where(d => d.Network == NetworkScope && selected.Contains(d.Mac)).ToList();
        var previous = devices.Select(d => (Device: d, d.Kind, d.PersonId, d.IsPrimary)).ToList();
        var people = Engine.Data.People.Select(p => (Person: p, p.State, p.ChangedAt)).ToList();
        foreach (var d in devices) { d.Kind = kind; d.PersonId = null; d.IsPrimary = false; }
        Engine.ReconcilePeople(DateTimeOffset.UtcNow);
        try { Flush(true); }
        catch { foreach (var p in previous) { p.Device.Kind = p.Kind; p.Device.PersonId = p.PersonId; p.Device.IsPrimary = p.IsPrimary; } foreach (var p in people) { p.Person.State = p.State; p.Person.ChangedAt = p.ChangedAt; } throw; }
        Refresh();
    }
    public void ResetEverything()
    {
        var oldStartup = Engine.Data.Settings.StartWithWindows;
        ApplyStartup(new Settings().StartWithWindows);
        Snapshot defaults;
        try { defaults = Store.Reset(); }
        catch { ApplyStartup(oldStartup); throw; }
        epoch++; scanCancellation?.Cancel(); discovery.Reset(); reconnect.Stop(); refreshQueued = false;
        pendingEvents.Clear(); pendingObservations.Clear(); alerts.Clear();
        Engine.Data.Networks.Clear(); Engine.Data.Devices.Clear(); Engine.Data.People.Clear(); Engine.Data.Settings = defaults.Settings;
        Engine.ResetNetwork(); adapterId = defaults.Settings.InterfaceId; lastSaved = DateTimeOffset.UtcNow;
        ScanningPaused = false;
        timer.Interval = defaults.Settings.ScanIntervalSeconds * 1000;
        Monitoring = false; NetworkLabel = ""; DefaultNetworkName = ""; networkDescription = "";
        Status = "Reset complete · learning your network again…";
        Refresh(); if (!demo && !suspended) reconnect.Start();
    }
    public void ApplyStartup(bool enabled)
    {
        if (demo) return;
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled) key.SetValue("Presence", "\"" + Environment.ProcessPath + "\" --tray"); else key.DeleteValue("Presence", false);
    }
    public void ToggleScanning()
    {
        ScanningPaused = !ScanningPaused;
        if (ScanningPaused)
        {
            epoch++; scanCancellation?.Cancel(); discovery.Reset(); reconnect.Stop(); refreshQueued = false;
            Engine.Pause(); alerts.Clear(); Status = "Scanning paused · resume when you are ready"; Refresh();
        }
        else if (demo) { Engine.ResetNetwork(); Status = "Preview mode · no network scanning or notifications"; Refresh(); }
        else RestartDiscovery();
    }
    public void Refresh()
    {
        var home = Engine.Data.Devices.Count(d => d.Kind != DeviceKind.Ignore && d.Network == NetworkScope && d.State is PresenceState.Home or PresenceState.ProbablyHome);
        tray.Text = ScanningPaused ? "Presence · scanning paused" : Monitoring ? "Presence · " + home + " devices present" : "Presence · monitoring paused";
        Changed?.Invoke();
    }
    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (window.IsDisposed || Stopping || e.Mode == PowerModes.StatusChange) return;
        window.BeginInvoke(() => { suspended = e.Mode == PowerModes.Suspend; RestartDiscovery(); });
    }
    private void NetworkChanged(object? sender, EventArgs e)
    {
        if (!Stopping && !window.IsDisposed) window.BeginInvoke(RestartDiscovery);
    }
    private void NetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e) => NetworkChanged(sender, e);
    private void RestartDiscovery()
    {
        if (Stopping || demo) return;
        if (IsFollower) { if (!suspended) _ = PollLink(); return; }
        epoch++; scanCancellation?.Cancel(); discovery.Reset(); Engine.ResetNetwork(); Monitoring = false; NetworkLabel = "";
        Status = ScanningPaused ? "Scanning paused · resume when you are ready" : suspended ? "Paused while the computer sleeps" : "Connecting to your network…"; Refresh();
        // Coalesce the address/availability burst while Windows acquires a gateway.
        refreshQueued = false; reconnect.Stop();
        if (!suspended && !ScanningPaused) reconnect.Start();
    }
    public void Exit()
    {
        if (Stopping) return;
        try { if (!IsFollower) Flush(true); } catch (Exception ex) { MessageBox.Show("Recent history could not be saved. Presence is still running.\n" + ex.Message, "Presence"); return; }
        Stopping = true; cancel.Cancel(); discovery.Reset(); timer.Stop(); repaint.Stop(); reconnect.Stop(); tray.Visible = false; window.AllowClose = true; window.Close(); ExitThread();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !resourcesDisposed) { resourcesDisposed = true; Stopping = true; cancel.Cancel(); linkHost?.Dispose(); linkClient?.Dispose(); SystemEvents.PowerModeChanged -= PowerChanged; System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= NetworkChanged; System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= NetworkAvailabilityChanged; discovery.Dispose(); alerts.Dispose(); timer.Dispose(); repaint.Dispose(); reconnect.Dispose(); tray.Dispose(); window.Dispose(); Store.Dispose(); cancel.Dispose(); }
        base.Dispose(disposing);
    }
    private static void SeedDemo(Snapshot data)
    {
        data.Devices.Clear(); data.People.Clear(); var now = DateTimeOffset.Now;
        var gev = new Person { Name = "Gev", State = PresenceState.Home, ChangedAt = now.AddMinutes(-18) };
        var weston = new Person { Name = "Weston", State = PresenceState.ProbablyHome, ChangedAt = now.AddMinutes(-29) };
        var mom = new Person { Name = "Mom", State = PresenceState.Away, ChangedAt = now.AddHours(-3) }; data.People.AddRange([gev, weston, mom]);
        data.Devices.AddRange(new[] { new Device { Mac = "02:00:00:00:00:01", Name = "Gev’s phone", Ip = "192.0.2.10", Kind = DeviceKind.Person, PersonId = gev.Id, IsPrimary = true, State = gev.State }, new Device { Mac = "02:00:00:00:00:02", Name = "Weston’s phone", Ip = "192.0.2.11", Kind = DeviceKind.Person, PersonId = weston.Id, IsPrimary = true, State = weston.State }, new Device { Mac = "02:00:00:00:00:03", Name = "Mom’s phone", Ip = "192.0.2.12", Kind = DeviceKind.Person, PersonId = mom.Id, IsPrimary = true, State = mom.State }, new Device { Mac = "02:00:00:00:00:04", Hostname = "iPhone", Vendor = "Private MAC", Ip = "192.0.2.14", State = PresenceState.Home, Kind = DeviceKind.Unknown } });
        foreach (var d in data.Devices) { d.FirstSeen = now.AddDays(-3); d.LastSeen = d.State == PresenceState.Away ? now.AddHours(-3) : now; d.Network = "demo"; d.Announced = true; }
    }
}
