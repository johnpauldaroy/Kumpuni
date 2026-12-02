namespace Kumpuni;

internal enum CheckState { Pass, Fail, Unknown }

// One plain-language line of the checklist. Labels carry no host, share or account names so they can be exported.
internal sealed record CheckLine(CheckState State, string Label, string? Note = null)
{
    public string Symbol => State switch { CheckState.Pass => "✔", CheckState.Fail => "✘", _ => "?" };
}

internal sealed record ReportSummary(bool Healthy, string Headline, string NextStep, string Owner, CheckLine[] Checks)
{
    public static ReportSummary Build(Target target, Report report, Decision decision)
    {
        CheckLine[] checks = report.Sharing is { LocalHost: true } host ? HostChecks(report, host) : ClientChecks(target, report);
        // Optional follow-ups on a working printer do not count as a problem.
        bool healthy = checks.All(check => check.State == CheckState.Pass)
            && decision.Action is Repair.None or Repair.Reconnect or Repair.SetDefault or Repair.TestPage;
        string next = decision.Action == Repair.None
            ? decision.Details
            : $"Click \"{MainForm.ActionLabel(decision.Action)}\". {decision.Details}";
        return new(healthy, healthy ? $"No problem found. {decision.Finding}" : decision.Finding, next, decision.Owner, checks);
    }

    private static CheckLine[] ClientChecks(Target target, Report report)
    {
        ConnectivityEvidence? link = report.Connectivity;
        SmbSessionCheck? session = link?.Session;
        Observation? queue = report.Queue;
        bool sessionOpened = session is { Error: 0 } or { IpcError: 0 };
        var lines = new List<CheckLine>
        {
            From(report.Inventory?.SpoolerState is uint spooler ? spooler == 4 : null, "Print Spooler is running on this PC",
                "Windows cannot print while it is stopped."),
            From(report.Network?.NameResolved, "Print host name was found on the network", "Check the computer name and network connection."),
            From(report.Network?.Smb, "Print host answers for file and printer sharing (TCP 445)",
                "The host may be off, on another network, or blocked by its firewall."),
            From(report.Network?.RpcMapper, "Print host answers for printer services (TCP 135)",
                "The host firewall may block printer services."),
        };
        if (link?.Health is not null)
            lines.Add(From(!link.ClientBindingOff, "Client for Microsoft Networks is turned on", "This PC cannot open shared folders or printers without it."));
        lines.Add(From(session is null ? null : sessionOpened, "This PC can sign in to the print host",
            session is null ? null : $"Windows error {Diagnose.CodeText(session.IpcError is int ipc and not 0 ? ipc : session.Error)}."));
        lines.Add(From(session is { Error: 0 } ? session.SharePublished : null, "The printer is shared on the host under this name",
            "Check the exact share name on the host."));
        lines.Add(From(link?.PrintServerError is int rpc ? rpc == 0 : null, "Host printer service accepts this PC (print RPC)",
            link?.PrintServerError is int rpcError and not 0 ? $"Windows error {Diagnose.CodeText(rpcError)}." : null));
        lines.Add(From(queue is null ? null : queue.Code == 0, "The printer queue on the host opens",
            queue is { Code: not 0 } ? $"Windows error {Diagnose.CodeText(queue.Code)}." : null));
        if (queue is { Code: 0, QueueStatus: uint status })
            lines.Add(From((status & Diagnose.QueueNeedsAttention) == 0, "The printer reports no paused, offline or paper problem",
                "Check the printer and its queue on the host."));

        bool? connected = report.Inventory is { InventoryError: 0 } inventory
            ? inventory.Connections.Any(name => Diagnose.Same(name, target.Path)) : null;
        if (report.LocalPortQueue is not null && connected != true)
        {
            lines.Add(new(CheckState.Pass, "The printer is installed on this PC through a local queue",
                "Windows refused the standard connection, so this PC prints over file sharing instead."));
            lines.Add(From(report.HostCredentialSaved, "This Windows user has a saved account for the print host",
                "Without it the host receives this user's jobs as Guest and they stall."));
        }
        else
            lines.Add(From(connected, "The printer is installed for this Windows user", "Use the recommended action below to add it."));
        return lines.ToArray();
    }

    private static CheckLine[] HostChecks(Report report, SharingEvidence host)
    {
        ConnectivityEvidence? link = report.Connectivity;
        var lines = new List<CheckLine>
        {
            From(host.Spooler.State is uint spooler ? spooler == 4 : null, "Print Spooler is running on this host", "Clients cannot print while it is stopped."),
            From(host.SharedQueuePresent, "This printer is shared under the selected name", "Check the share name on the printer's Sharing tab."),
            From(host.Server.State is uint server ? server == 4 : null, "Server service (file and printer sharing) is running", "Clients cannot reach shared printers without it."),
            From(!SharingSettings.RemoteSpoolerBlocked(host.RemoteSpooler), "Policy allows clients to connect to printers", "A policy blocks incoming print connections."),
        };
        if (link?.Health is not null)
        {
            lines.Add(From(!link.ServerBindingOff, "File and Printer Sharing is turned on for the network adapter", "Clients cannot open a session to this PC."));
            lines.Add(From(!link.PublicNetwork, "The network is set to Private", "Windows blocks sharing on Public networks."));
        }
        if (host.Firewall is FirewallReading firewall && firewall.ActiveProfiles != 0)
            lines.Add(From((firewall.EnabledLocally & firewall.ActiveProfiles) == firewall.ActiveProfiles, "Windows Firewall is on with sharing rules",
                "Kumpuni turns it on with the printer sharing rules."));
        if (link?.Session is SmbSessionCheck self)
            lines.Add(From(self.Error == 0, "This PC can open a sharing session to itself", $"Windows error {Diagnose.CodeText(self.Error)}."));
        lines.Add(From(host.Privacy is { Error: 0 } privacy ? privacy.Value != 0 : null, "Print connection security is at the Windows default",
            "RPC privacy is turned off on this host."));
        if (report.Advanced?.Spool is SpoolStorage spool && spool.FreeBytes is ulong free)
            lines.Add(From(free > 0, "The spool disk has free space", "Print jobs cannot be stored."));
        if (report.Advanced?.Queue?.Jobs is { Error: 0 } jobs)
        {
            lines.Add(From(jobs.GuestOwned == 0, "No jobs on this printer came from a Guest sign-in",
                $"{jobs.GuestOwned} Guest job(s) will stall. Close the Guest connections, then save a host account on those clients."));
            lines.Add(From(jobs.Blocked == 0, "No print jobs are stuck in this queue", $"{jobs.Blocked} job(s) need attention."));
        }
        return lines.ToArray();
    }

    private static CheckLine From(bool? passed, string label, string? failure) => passed switch
    {
        true => new(CheckState.Pass, label),
        false => new(CheckState.Fail, label, failure),
        null => new(CheckState.Unknown, label, "Not checked or Windows did not answer.")
    };
}
