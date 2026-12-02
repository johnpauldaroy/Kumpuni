using System.Runtime.InteropServices;

namespace Kumpuni;

// Windows can refuse the print RPC connection (0x0000011B) while the share still accepts SMB writes.
// A local queue on a Local Port named after the UNC path sends rendered jobs over SMB instead of print RPC,
// so the host keeps its RPC privacy requirement.
internal static class LocalPortFallback
{
    internal const int ConnectionRefused = 283;
    private const int CredentialMissing = 1168;
    private const int DriverMissing = 1797;

    internal static bool Eligible(Report report) => report is
    {
        Machine.Workstation: true,
        Sharing: null or { LocalHost: false },
        Network.Smb: true,
        Connectivity.Session: { Error: 0, SharePublished: true }
    };

    internal static Decision Offer() => new("Windows refused the shared printer connection with 0x0000011B.",
        "Client user or print host administrator",
        "The host publishes the share over SMB, but Windows refused the print RPC connection. Kumpuni can create a local queue on this PC "
        + "that sends jobs to the share over SMB through a Local Port, signed in with a host account saved in Windows. "
        + "This keeps print RPC security on the host. Applications then print to the new local queue.",
        Repair.LocalPortQueue);

    internal static Decision InUse(string queue) => new($"This PC prints to the share through the local queue \"{queue}\".",
        "Client user",
        "Windows refused the standard shared connection, so this queue sends jobs over SMB through a Local Port with the host account saved in Windows. "
        + "Print from it. If its jobs stall on the host with the owner Guest, sign in to the print host again and choose Save in Windows.");

    // The queue is shared by every Windows user on this PC, but each user needs their own saved host account.
    internal static Decision NeedsCredential(string queue) => new(
        $"The local queue \"{queue}\" exists, but this Windows user has no saved account for the print host.",
        "Client user",
        "Jobs from this user would reach the host as Guest and stall. Sign in to the print host and choose Save in Windows.",
        Repair.SignInToHost);

    // A failed Connect is superseded when the same run then verified the local queue.
    internal static bool Superseded(SharedRepairStep step, IReadOnlyList<SharedRepairStep> steps) =>
        step is { Action: Repair.Connect, Result.Code: ConnectionRefused }
        && steps.Any(later => later is { Action: Repair.LocalPortQueue, Result.Verified: true } && later.StartedAt >= step.FinishedAt);

    public static async Task<ActionResult> ApplyAsync(Target target, Form? owner)
    {
        if (MessageBox.Show(owner,
            $"{target.Path}\n\nWindows refused the standard shared connection (0x0000011B). Create a local queue on this PC that prints to this share "
            + "through a Local Port? Kumpuni uses a host account saved in Windows, reuses the matching driver already installed on this PC "
            + "and sends one test page. Windows asks for administrator approval.",
            MainForm.ActionLabel(Repair.LocalPortQueue), MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return new("The local queue was not created.", Code: 1223);

        if (!HasSavedCredential(target.Host))
        {
            ActionResult signIn = await HostSignIn.SignInAsync(target, owner);
            if (!signIn.Verified)
                return signIn;
            if (!HasSavedCredential(target.Host))
                return new("Choose Save in Windows when you sign in. The local queue needs a saved host account, "
                    + "otherwise the host receives its jobs as Guest.", Code: CredentialMissing);
        }

        QueueProbe? host = await Bounded(() => NativePrinting.ReadQueue(target.Path, live: true), TimeSpan.FromSeconds(30));
        if (host?.Details?.Driver is not string driver)
            return new("Windows did not return the driver name of the host queue in time. No local queue was created.",
                Code: host is null ? 1460 : host.OpenError != 0 ? host.OpenError : host.DetailsError != 0 ? host.DetailsError : 13);

        int? guestJobsBefore = await Bounded(() => NativePrinting.CountGuestJobs(target.Path), TimeSpan.FromSeconds(15));
        int code = await Worker.RunTechnicianActionAsync(TechnicianAction.CreateLocalPortQueue, [target.Path, driver]);
        if (code != 0)
            return DescribeFailure(code, driver);

        string? queue = await Bounded(() => NativePrinting.FindLocalPortQueue(target.Path), TimeSpan.FromSeconds(15));
        if (queue is null)
            return new("Windows did not list a local queue for this share after setup.", Code: 1801);

        ActionResult test = (await Worker.RunAsync("--console-test", queue, printJob: true))?.Action
            ?? new("Windows did not confirm the test page.");
        if (!test.Verified)
            return test with { Message = $"The local queue \"{queue}\" is ready, but the test page failed. {test.Message}" };

        // Jobs written as Guest stay in Spooling on the host. Compare against the count taken before the test.
        for (int attempt = 0; guestJobsBefore is int before && attempt < 6; attempt++)
        {
            await Task.Delay(1000);
            if (await Bounded(() => NativePrinting.CountGuestJobs(target.Path), TimeSpan.FromSeconds(10)) is int after && after > before)
                return new($"The local queue \"{queue}\" sent the test page, but the host received it as Guest. "
                    + "Sign out of Windows and back in, or restart this PC, so Windows drops the earlier guest session, then print again. "
                    + "If it still arrives as Guest, the host does not accept the saved account.", Code: 1326, JobState: "Received by the host as Guest");
        }

        return new($"Windows created the local queue \"{queue}\" on port {target.Path} and accepted a test page. "
            + "Check the printer, then print from this queue.", Verified: true, JobState: test.JobState);
    }

    // Runs a Windows print call with a time limit; null when it did not return in time.
    private static async Task<T?> Bounded<T>(Func<T?> read, TimeSpan limit)
    {
        try { return await Task.Run(read).WaitAsync(limit); }
        catch (TimeoutException) { return default; }
    }

    private static ActionResult DescribeFailure(int code, string driver) => code switch
    {
        1460 => new("Windows did not finish creating the local queue in time. If an administrator prompt is open on the PC, "
            + "answer it there (remote tools may not show it), then run the check again.", Code: code),
        1223 => new("Administrator approval was cancelled. No local queue was created.", Code: code),
        DriverMissing => new($"The driver \"{driver}\" is not installed on this PC for its architecture. "
            + "Install it from the manufacturer or with Stage approved driver, then retry.", Code: code),
        5 => new("Windows denied the local queue setup. Use an administrator account when Windows asks for approval.", Code: code),
        87 => new("This PC or share path is not eligible for a local queue.", Code: code),
        170 => new("Another Kumpuni administrator action is running. Try again when it finishes.", Code: code),
        _ => new("Windows could not create the local port or queue.", Code: code)
    };

    // An IP address keeps all its octets; a DNS name drops its domain.
    internal static string ShortHost(string host) =>
        System.Net.IPAddress.TryParse(host, out _) ? host : host.Split('.')[0];

    internal static bool HasSavedCredential(string host) => SavedAccount(host, out bool found) is not null || found;

    internal static string? SavedAccount(string host) => SavedAccount(host, out _);

    // Reads the user name of the Windows credential saved for the host. The password is never read.
    private static string? SavedAccount(string host, out bool found)
    {
        found = false;
        foreach (string name in new[] { host, ShortHost(host) }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!CredReadW(name, 2, 0, out IntPtr credential)) // CRED_TYPE_DOMAIN_PASSWORD, as written by cmdkey /add.
                continue;
            try
            {
                found = true;
                IntPtr user = Marshal.PtrToStructure<Credential>(credential).UserName;
                return user == IntPtr.Zero ? null : Marshal.PtrToStringUni(user);
            }
            finally { CredFree(credential); }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public IntPtr TargetName, Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}

internal static partial class NativePrinting
{
    private const uint ServerAdminister = 1;
    private const int AlreadyExists = 183;
    private const int PortAlreadyExists = 1802;

    public static string? FindLocalPortQueue(string path)
    {
        Catalog<QueueEntry> queues = LocalQueues();
        return queues.Items.FirstOrDefault(queue => queue.Scope != QueueScope.SharedConnection
            && ConsoleHealth.PortNames(queue.Details?.Port).ToArray() is [string port] && Diagnose.Same(port, path))?.Name;
    }

    // Counts jobs on the host queue whose owner is the Guest account. Null when the queue cannot be read.
    public static int? CountGuestJobs(string path)
    {
        var defaults = new PrinterDefaults { DesiredAccess = PrintAccess };
        if (!OpenPrinterW(path, out IntPtr handle, in defaults))
            return null;
        try
        {
            Catalog<string> owners = ReadCatalog<JobInfo1, string>((IntPtr buffer, int size, out int needed, out int count) =>
                EnumJobsW(handle, 0, QueueJobLimit, 1, buffer, size, out needed, out count), job => Text(job.User) ?? "");
            return owners.Error == 0 ? owners.Items.Count(IsGuest) : null;
        }
        finally { ClosePrinter(handle); }
    }

    internal static bool IsGuest(string owner) =>
        Diagnose.Same(owner, "Guest") || owner.EndsWith(@"\Guest", StringComparison.OrdinalIgnoreCase);

    internal static string LocalPortQueueName(Target target) =>
        $"{target.Share} ({LocalPortFallback.ShortHost(target.Host)})".Replace(',', ' ');

    // Called by the elevated technician worker after it acquires the local repair lock.
    public static int CreateLocalPortQueue(string path, string driver)
    {
        if (Target.Parse(path) is not Target target || target.Path != path || SharingSettings.IsLocalHost(target)
            || !Machine.Read().Workstation || driver.Length is 0 or > 256 || driver.Any(char.IsControl))
            return 87;

        Catalog<DriverEntry> drivers = InstalledDrivers();
        if (drivers.Error != 0)
            return drivers.Error;
        string environment = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "Windows x64", Architecture.Arm64 => "Windows ARM64", _ => "Windows NT x86"
        };
        DriverEntry? installed = drivers.Items.FirstOrDefault(entry => Diagnose.Same(entry.Name, driver)
            && Diagnose.Same(entry.Environment, environment));
        if (installed is null)
            return 1797;

        if (FindLocalPortQueue(path) is not null)
            return 0;

        Catalog<PortEntry> ports = InstalledPorts();
        if (ports.Error != 0)
            return ports.Error;
        if (!ports.Items.Any(port => Diagnose.Same(port.Name, path)))
        {
            int added = AddLocalPort(path);
            if (added is not (0 or AlreadyExists or PortAlreadyExists))
                return added;
        }

        Catalog<QueueEntry> queues = LocalQueues();
        if (queues.Error != 0)
            return queues.Error;
        string baseName = LocalPortQueueName(target);
        string name = baseName;
        for (int suffix = 2; queues.Items.Any(queue => Diagnose.Same(queue.Name, name)); suffix++)
            name = $"{baseName} {suffix}";

        var strings = new List<IntPtr>();
        IntPtr Allocate(string value) { IntPtr text = Marshal.StringToHGlobalUni(value); strings.Add(text); return text; }
        IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<PrinterInfo2>());
        try
        {
            var info = new PrinterInfo2
            {
                PrinterName = Allocate(name), PortName = Allocate(path), DriverName = Allocate(installed.Name),
                PrintProcessor = Allocate("winprint"), DataType = Allocate("RAW"),
                Comment = Allocate($"Created by Kumpuni. Sends jobs to {path} over SMB.")
            };
            Marshal.StructureToPtr(info, buffer, false);
            IntPtr printer = AddPrinterW(null, 2, buffer);
            if (printer == IntPtr.Zero)
                return LastError();
            ClosePrinter(printer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            strings.ForEach(Marshal.FreeHGlobal);
        }

        return FindLocalPortQueue(path) is not null ? 0 : QueueHasChanged;
    }

    private static int AddLocalPort(string port)
    {
        var defaults = new PrinterDefaults { DesiredAccess = ServerAdminister };
        if (!OpenPrinterW(",XcvMonitor Local Port", out IntPtr monitor, in defaults))
            return LastError();
        IntPtr input = Marshal.StringToHGlobalUni(port);
        try
        {
            uint size = (uint)((port.Length + 1) * sizeof(char));
            return XcvDataW(monitor, "AddPort", input, size, IntPtr.Zero, 0, out _, out uint status) ? unchecked((int)status) : LastError();
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            ClosePrinter(monitor);
        }
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr AddPrinterW(string? server, uint level, IntPtr info);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool XcvDataW(IntPtr handle, string dataName, IntPtr input, uint inputSize,
        IntPtr output, uint outputSize, out uint needed, out uint status);
}
