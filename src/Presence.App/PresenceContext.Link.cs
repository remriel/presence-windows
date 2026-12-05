using System.Text.Json;
using Presence.Core;

namespace Presence.App;

internal sealed partial class PresenceContext
{
    private readonly PresenceLinkClient? linkClient;
    private PresenceLinkHost? linkHost;
    private LinkConfig? linkHostConfig;
    private DateTimeOffset nextHostAttempt;
    private LinkSnapshot? linkState;
    private string linkProblem = "";
    private bool linkBusy;
    internal bool IsFollower => linkClient is not null;
    internal bool LinkConnected { get; private set; }
    private const int LinkHistoryLimit = 12000;

    private void StartLinkHost(LinkConfig cfg)
    {
        linkHostConfig = cfg;
        if (linkHost is not null || DateTimeOffset.UtcNow < nextHostAttempt || Stopping) return;
        nextHostAttempt = DateTimeOffset.UtcNow.AddSeconds(20);
        try
        {
            linkHost = new(cfg, window, ReadLinkSnapshot, ApplyLinkCommand, Token);
            linkProblem = "";
        }
        catch (Exception) { linkProblem = " · Presence Link listener unavailable; retrying"; }
    }
    private LinkSnapshot ReadLinkSnapshot()
    {
        var portable = new Snapshot { Devices = Engine.Data.Devices, People = Engine.Data.People, Networks = Engine.Data.Networks,
            Settings = new Settings() };
        return new(1, portable, NetworkScope, NetworkLabel, DefaultNetworkName, Status, Monitoring, Store.History(limit: LinkHistoryLimit), DateTimeOffset.UtcNow);
    }
    private static string DeviceEditStamp(Device d) => JsonSerializer.Serialize(new { d.Mac, d.Kind, d.Name, d.PersonId, d.IsPrimary, d.Category });
    private void ApplyLinkCommand(LinkCommand command)
    {
        if (Stopping || command.Scope == "" || command.Scope != NetworkScope) throw new InvalidOperationException();
        switch (command.Kind)
        {
            case "device":
                var dev = Engine.Data.Devices.FirstOrDefault(x => x.Mac == command.Mac && x.Network == command.Scope);
                if (dev is null || command.Expected != DeviceEditStamp(dev)) throw new InvalidOperationException();
                if (!Enum.IsDefined(command.Tracking)) throw new ArgumentException();
                SaveDevice(dev, command.Name ?? "", command.Tracking, command.Person ?? "", command.Primary, command.Category);
                break;
            case "bulk":
                SetDeviceKinds(command.Macs ?? [], command.Tracking);
                break;
            case "network":
                SaveNetwork(command.Scope, command.Name ?? "");
                break;
            case "forget":
                if (command.Name is null || !Engine.Data.Networks.Any(n => n.Scope == command.Name)) throw new InvalidOperationException();
                ForgetNetwork(command.Name);
                break;
            default: throw new ArgumentException();
        }
    }
    private async Task PollLink()
    {
        if (linkBusy || Stopping || linkClient is null) return;
        linkBusy = true;
        try
        {
            var state = await linkClient.Read(Token);
            if (Stopping) return;
            linkState = state;
            LinkConnected = true;
            var data = Engine.Data;
            data.Devices = state.Data.Devices; data.People = state.Data.People; data.Networks = state.Data.Networks;
            NetworkLabel = state.NetworkLabel; DefaultNetworkName = state.DefaultNetworkName; Monitoring = state.Monitoring;
            Status = "Synced with Presence host at " + state.At.ToLocalTime().ToString("T") + (state.Monitoring ? "" : " · host is not scanning");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or InvalidOperationException)
        {
            if (Stopping) return;
            LinkConnected = false;
            Status = linkState is null ? "Waiting for Presence host · reconnecting automatically" :
                "Host disconnected · showing last sync at " + linkState.At.ToLocalTime().ToString("T");
        }
        finally { linkBusy = false; if (!Stopping) Refresh(); }
    }
    private void SendLinkCommand(LinkCommand cmd)
    {
        if (linkClient is null || !LinkConnected) throw new InvalidOperationException("The Presence host is offline. No changes were saved.");
        try { linkClient.Write(cmd, Token).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        { throw new InvalidOperationException("The host did not confirm the edit. Reconnect and check the entry before retrying.", ex); }
        window.BeginInvoke(async () => await PollLink());
    }
    internal List<PresenceEvent> ReadHistory(string? mac = null, string? person = null, int limit = 300)
    {
        if (!IsFollower) return Store.History(mac, person, limit);
        return (linkState?.History ?? []).Where(x => (mac is null && person is null) ||
            (mac is not null && x.Mac == mac) || (person is not null && x.PersonId == person)).Take(limit).ToList();
    }
    internal List<PresenceEvent> ReadTimeline(DateTimeOffset from, IReadOnlyCollection<string> macs)
    {
        if (!IsFollower) return Store.TimelineHistory(from, macs);
        var set = macs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (linkState?.History ?? []).Where(e => e.At >= from && e.Mac is not null && set.Contains(e.Mac)).OrderBy(e => e.At).ToList();
    }
}
