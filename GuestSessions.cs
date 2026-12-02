namespace Kumpuni;

// A client that reached the host as Guest keeps that SMB session after a host account is saved,
// and its jobs stall in Spooling or Deleting. Only the host can close the session and release the jobs.
internal static class GuestSessions
{
    internal const int GuestJobsRemain = 20010;
    internal const int SessionCloseFailed = 20011;

    internal static Decision Finding(int jobs) => new($"{jobs} job(s) on this printer came from a client signed in as Guest.",
        "Print host administrator",
        "Guest jobs stall in Spooling or Deleting and block the queue. Check and repair closes Guest connections to this PC, "
        + "cancels the Guest jobs on this printer, and restarts the Print Spooler only when every remaining job on this PC is a stuck Guest job. "
        + "Affected clients then need a saved host account (Sign in to print host on the client).",
        Repair.CloseGuestSessions);

    // Called by the elevated host worker after it acquires the local repair lock.
    public static int Apply(Target target)
    {
        if (!SharingSettings.IsLocalHost(target))
            return 87;
        Catalog<QueueEntry> queues = NativePrinting.LocalQueues();
        if (queues.Error != 0)
            return queues.Error;
        if (queues.Items.FirstOrDefault(queue => queue.Scope == QueueScope.SharedHere
            && Diagnose.Same(queue.Details?.Share, target.Share)) is not QueueEntry selected)
            return 1801;

        (string? closed, int error) = PowerShellJson.RunAsync(CloseScript, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        if (error != 0 || closed?.Trim() is not ("\"ok\""))
            return error != 0 ? error : SessionCloseFailed;
        Thread.Sleep(3000);

        foreach (JobSelection job in GuestJobs(selected.Name))
            NativePrinting.ChangeQueueJob(selected.Name, job.Id, job.Stamp, PrintJobAction.Cancel);
        Thread.Sleep(3000);
        if (GuestJobs(selected.Name).Length == 0)
            return 0;

        // Jobs held by a closed session can stay in Deleting until the spooler restarts.
        // Restart only when no other user's job could be lost.
        bool onlyGuestJobs = queues.Items.Where(queue => queue.Scope != QueueScope.SharedConnection)
            .All(queue => NativePrinting.QueueJobsForTechnician(queue.Name) is { Error: 0 } jobs
                && jobs.Items.All(job => NativePrinting.IsGuest(job.Owner ?? "")));
        if (!onlyGuestJobs)
            return GuestJobsRemain;
        (string? restarted, error) = PowerShellJson.RunAsync(RestartScript, TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        if (error != 0 || restarted?.Trim() != "\"ok\"")
            return error != 0 ? error : GuestJobsRemain;
        Thread.Sleep(2000);
        return GuestJobs(selected.Name).Length == 0 ? 0 : GuestJobsRemain;
    }

    private static JobSelection[] GuestJobs(string queue) =>
        NativePrinting.QueueJobsForTechnician(queue).Items.Where(job => NativePrinting.IsGuest(job.Owner ?? "")).ToArray();

    private const string CloseScript = """
        $ErrorActionPreference = 'Stop'
        Get-SmbSession | Where-Object { $_.ClientUserName -like '*\Guest' } | Close-SmbSession -Force
        'ok' | ConvertTo-Json
        """;

    private const string RestartScript = """
        $ErrorActionPreference = 'Stop'
        Restart-Service -Name Spooler -Force
        if ((Get-Service -Name Spooler).Status -ne 'Running') { Start-Service -Name Spooler }
        'ok' | ConvertTo-Json
        """;
}
